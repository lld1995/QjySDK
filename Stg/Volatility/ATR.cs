using Common;
using Model;
using Skender.Stock.Indicators;
using stgInterface;
using System;
using System.Linq;
using static Model.EnumDef;
using System.Collections.Generic;

namespace QjySDK.Stg
{
    /// <summary>
    /// 标准ATR交易策略（真实波幅）
    /// 策略逻辑：
    /// - 波动率突破：收盘价超过上一根收盘价+倍数×ATR做多；跌破上一根收盘价-倍数×ATR做空
    /// - ATR通道突破：收盘价上穿中轨+倍数×ATR的上轨做多；下穿中轨-倍数×ATR的下轨做空
    /// 指标口径：Skender.Stock.Indicators 的 GetAtr / GetSma
    ///          TR = max(最高价-最低价, |最高价-前收|, |最低价-前收|)，ATR 为 TR 的 N 周期均值(Wilder平滑)
    ///          通道：中轨 = MA(收盘价, maPeriod)，上下轨 = 中轨 ± 倍数×ATR
    /// </summary>
    public class ATR : StgBase
    {
        public ATR()
        {
        }

        public ATR(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // ATR参数
            sd.ArgDic["period"] = 14;               // ATR计算周期
            sd.ArgDic["multiplier"] = 1.5m;         // ATR倍数
            sd.ArgDic["maPeriod"] = 20;             // 通道中轨均线周期
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period"] = new ArgDesc() { Text = "ATR周期", Explain = "ATR计算周期，通常为14", Type = "number" };
            sd.ArgDescDic["multiplier"] = new ArgDesc() { Text = "ATR倍数", Explain = "通道宽度为ATR的倍数，通常为1.5", Type = "number" };
            sd.ArgDescDic["maPeriod"] = new ArgDesc() { Text = "均线周期", Explain = "信号模式1中通道中轨均线的周期，通常为20", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:波动率突破|1:ATR通道突破", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // ATR颜色配置：ATR画在副图，通道三条线画在主图
            sd.ColorDic["sub0-ATR"] = "#F0B90B";
            sd.ColorDic["main-ATR_Mid"] = "#9E9E9E";
            sd.ColorDic["main-ATR_Upper"] = "#F6465D";
            sd.ColorDic["main-ATR_Lower"] = "#0ECB81";

            return sd;
        }

        private class State
        {
            public int Status { get; set; }     // 0:空仓 1:多头 2:空头
            public decimal Num { get; set; }    // 持仓数量
            public decimal EntryPrice { get; set; } // 入场价格
        }

        private Dictionary<string, State> _stateDic = new Dictionary<string, State>();

        public override void OnBar(Period period, TableUnit tu, bool isFinal, SkQuote tq)
        {
            base.OnBar(period, tu, isFinal, tq);

            if (!isFinal) return;

            int periodN = Convert.ToInt32(ArgDic["period"]);
            double multiplier = Convert.ToDouble(ArgDic["multiplier"]);
            int maPeriod = Convert.ToInt32(ArgDic["maPeriod"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);

            var q = tu.QuoteList.Last();

            // 计算ATR指标：当前K线和上一根K线的值，数据不足(预热期)时为null；周期<=0时不调用库(视为未就绪)
            double? atr1 = null;
            double? atr2 = null;
            double? sma1 = null;
            double? sma2 = null;
            if (periodN > 0)
            {
                var atrList = tu.QuoteList.GetAtr(periodN).ToList();
                int last = atrList.Count - 1;
                if (last >= 1)
                {
                    atr1 = atrList[last].Atr;
                    atr2 = atrList[last - 1].Atr;
                }
            }
            if (maPeriod > 0)
            {
                var smaList = tu.QuoteList.GetSma(maPeriod).ToList();
                int last = smaList.Count - 1;
                if (last >= 1)
                {
                    sma1 = smaList[last].Sma;
                    sma2 = smaList[last - 1].Sma;
                }
            }

            // 收盘价当前与上一根（K线数不足2根时上一根为null）
            double? close1 = (double)q.Close;
            double? close2 = null;
            if (tu.QuoteList.Count >= 2)
            {
                close2 = (double)tu.QuoteList[tu.QuoteList.Count - 2].Close;
            }

            // 当前通道上下轨 = 中轨 ± 倍数×ATR（未就绪时为null）
            double? upper1 = null;
            double? lower1 = null;
            if (sma1.HasValue && atr1.HasValue)
            {
                upper1 = sma1.Value + multiplier * atr1.Value;
                lower1 = sma1.Value - multiplier * atr1.Value;
            }

            // 绘制ATR指标：ATR画在副图，通道三条线画在主图（两种模式都画，便于观察；未就绪时不画）
            if (atr1.HasValue) Plot("sub0", "ATR", PlotType.LINE, atr1);
            if (sma1.HasValue) Plot("main", "ATR_Mid", PlotType.LINE, sma1);
            if (upper1.HasValue) Plot("main", "ATR_Upper", PlotType.LINE, upper1);
            if (lower1.HasValue) Plot("main", "ATR_Lower", PlotType.LINE, lower1);

            // 获取或创建状态
            State s = null;
            var sk = tu.GetStateKey();
            if (_stateDic.ContainsKey(sk))
            {
                s = _stateDic[sk];
            }
            else
            {
                s = new State();
                _stateDic[sk] = s;
            }

            // 信号判断（指标预热期不产生信号，但下面的持仓管理照常执行）
            bool buySignal = false;
            bool sellSignal = false;
            bool exitLong = false;
            bool exitShort = false;

            if (atr1.HasValue)
            {
                if (signalMode == 1)
                {
                    // ATR通道突破模式：收盘价上穿上轨做多，下穿下轨做空（需当前与上一根通道均就绪）
                    if (sma1.HasValue && sma2.HasValue && atr2.HasValue && upper1.HasValue && lower1.HasValue)
                    {
                        double upper2 = sma2.Value + multiplier * atr2.Value;
                        double lower2 = sma2.Value - multiplier * atr2.Value;
                        buySignal = CrossesAbove(close2, upper2, close1, upper1);
                        sellSignal = CrossesBelow(close2, lower2, close1, lower1);
                        exitLong = sellSignal;
                        exitShort = buySignal;
                    }
                }
                else
                {
                    // 波动率突破模式：收盘价超过上一根收盘价+倍数×ATR做多，跌破上一根收盘价-倍数×ATR做空
                    if (close2.HasValue)
                    {
                        buySignal = close1.Value > close2.Value + multiplier * atr1.Value;
                        sellSignal = close1.Value < close2.Value - multiplier * atr1.Value;
                        exitLong = sellSignal;
                        exitShort = buySignal;
                    }
                }
            }

            // 计算手数（买不起一手时为0）
            var num = CalcLots(tu, q.Close);

            // 交易逻辑
            if (s.Status == 0)
            {
                // 空仓状态：寻找入场信号，买不起一手(num<=0)时不建仓
                if (buySignal && mode != 2 && num > 0)
                {
                    s.Status = 1;
                    s.Num = num;
                    s.EntryPrice = q.Close;
                    Trade(tu.MktSymbol, OrderType.BUY, q.Close, num, period, sendMode);
                }
                else if (sellSignal && mode != 1 && num > 0)
                {
                    s.Status = 2;
                    s.Num = num;
                    s.EntryPrice = q.Close;
                    Trade(tu.MktSymbol, OrderType.SELL, q.Close, num, period, sendMode);
                }
            }
            else if (s.Status == 1)
            {
                // 止损检查
                var stopLoss = Convert.ToDecimal(ArgDic["stopLoss"]);
                if (stopLoss > 0 && s.EntryPrice > 0 && q.Close < s.EntryPrice * (1 - stopLoss / 100m))
                {
                    Trade(tu.MktSymbol, OrderType.SELL_TO_COVER, q.Close, s.Num, period, sendMode);
                    s.Status = 0; s.Num = 0; s.EntryPrice = 0;
                    return;
                }

                // 多头持仓：出场信号平仓
                if (exitLong)
                {
                    Trade(tu.MktSymbol, OrderType.SELL_TO_COVER, q.Close, s.Num, period, sendMode);

                    // 判断是否反手做空
                    if (sellSignal && mode != 1 && num > 0)
                    {
                        s.Status = 2;
                        s.Num = num;
                        s.EntryPrice = q.Close;
                        Trade(tu.MktSymbol, OrderType.SELL, q.Close, num, period, sendMode);
                    }
                    else
                    {
                        s.Status = 0;
                        s.Num = 0;
                        s.EntryPrice = 0;
                    }
                }
            }
            else if (s.Status == 2)
            {
                // 止损检查
                var stopLoss2 = Convert.ToDecimal(ArgDic["stopLoss"]);
                if (stopLoss2 > 0 && s.EntryPrice > 0 && q.Close > s.EntryPrice * (1 + stopLoss2 / 100m))
                {
                    Trade(tu.MktSymbol, OrderType.BUY_TO_COVER, q.Close, s.Num, period, sendMode);
                    s.Status = 0; s.Num = 0; s.EntryPrice = 0;
                    return;
                }

                // 空头持仓：出场信号平仓
                if (exitShort)
                {
                    Trade(tu.MktSymbol, OrderType.BUY_TO_COVER, q.Close, s.Num, period, sendMode);

                    // 判断是否反手做多
                    if (buySignal && mode != 2 && num > 0)
                    {
                        s.Status = 1;
                        s.Num = num;
                        s.EntryPrice = q.Close;
                        Trade(tu.MktSymbol, OrderType.BUY, q.Close, num, period, sendMode);
                    }
                    else
                    {
                        s.Status = 0;
                        s.Num = 0;
                        s.EntryPrice = 0;
                    }
                }
            }
        }

        /// <summary>
        /// 上穿判断：上一根 a<=b 且当前 a>b；任一值为null(预热期)时返回false
        /// </summary>
        private static bool CrossesAbove(double? aPrev, double? bPrev, double? aCur, double? bCur)
        {
            if (!aPrev.HasValue || !bPrev.HasValue || !aCur.HasValue || !bCur.HasValue) return false;
            return aPrev <= bPrev && aCur > bCur;
        }

        /// <summary>
        /// 下穿判断：上一根 a>=b 且当前 a<b；任一值为null(预热期)时返回false
        /// </summary>
        private static bool CrossesBelow(double? aPrev, double? bPrev, double? aCur, double? bCur)
        {
            if (!aPrev.HasValue || !bPrev.HasValue || !aCur.HasValue || !bCur.HasValue) return false;
            return aPrev >= bPrev && aCur < bCur;
        }

        /// <summary>
        /// 按手数模式计算开仓手数；买不起一手时返回0（调用方据此不开仓）
        /// </summary>
        private decimal CalcLots(TableUnit tu, decimal price)
        {
            var num = Convert.ToDecimal(ArgDic["lots"]);
            if (Convert.ToInt32(ArgDic["lotsMode"]) == 1)
            {
                var sym = GetSymbol(tu.MktSymbol);
                decimal denom = price * sym.multiplier * sym.margin_ratio;
                if (denom <= 0) return 0;
                num = Convert.ToDecimal(ArgDic["money"]) / denom;
                if (sym.symbol_type == (int)SymbolType.COIN)
                {
                    // scale 非法时按 0 手处理
                    num = sym.scale <= 0 ? 0 : (int)(num * sym.scale) / (decimal)sym.scale;
                }
                else
                {
                    num = (int)num;
                }
            }
            return num;
        }
    }
}
