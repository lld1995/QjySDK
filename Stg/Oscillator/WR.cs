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
    /// 标准WR交易策略（威廉指标）
    /// 口径说明：Skender 库的 WilliamsR 值域为 -100~0；本策略换算为国内通达信口径 WR = -WilliamsR，
    ///          值域 0~100：WR越高表示收盘价越接近N日最低价(超卖)，WR越低表示越接近N日最高价(超买)。
    ///          WR = (N日最高价 - 收盘价)/(N日最高价 - N日最低价) * 100
    /// 策略逻辑：
    /// - 模式0(离开超买超卖区反转)：WR从超卖区(>=超卖线80)回落跌破超卖线做多；WR从超买区(<=超买线20)回升突破超买线做空
    /// - 模式1(中轴穿越)：WR下穿中轴线做多(收盘价转入N日区间上半部)；WR上穿中轴线做空
    /// </summary>
    public class WR : StgBase
    {
        public WR()
        {
        }

        public WR(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // WR参数
            sd.ArgDic["period"] = 14;               // WR计算周期
            sd.ArgDic["oversold"] = 80;             // 超卖线
            sd.ArgDic["overbought"] = 20;           // 超买线
            sd.ArgDic["midLine"] = 50;              // 中轴线
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period"] = new ArgDesc() { Text = "WR周期", Explain = "威廉指标计算周期，通常为14", Type = "number" };
            sd.ArgDescDic["oversold"] = new ArgDesc() { Text = "超卖线", Explain = "WR高于该值为超卖，从上方跌破时做多（与通达信一致）", Type = "number" };
            sd.ArgDescDic["overbought"] = new ArgDesc() { Text = "超买线", Explain = "WR低于该值为超买，从下方突破时做空（与通达信一致）", Type = "number" };
            sd.ArgDescDic["midLine"] = new ArgDesc() { Text = "中轴线", Explain = "信号模式1使用的中轴，通常为50", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:离开超买超卖区反转|1:中轴穿越", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // WR颜色配置
            sd.ColorDic["sub0-WR"] = "#2196F3";
            sd.ColorDic["sub0-Oversold"] = "#0ECB81";
            sd.ColorDic["sub0-Overbought"] = "#F6465D";
            sd.ColorDic["sub0-Mid"] = "#9E9E9E";

            // 中值线配置
            sd.MidValDic["sub0"] = 50;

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
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);
            double oversold = Convert.ToDouble(ArgDic["oversold"]);
            double overbought = Convert.ToDouble(ArgDic["overbought"]);
            double midLine = Convert.ToDouble(ArgDic["midLine"]);

            var q = tu.QuoteList.Last();

            // 计算WR指标：当前K线和上一根K线的值，数据不足(预热期)时为null
            double? wr1 = null;
            double? wr2 = null;
            if (periodN > 0)
            {
                var wrList = tu.QuoteList.GetWilliamsR(periodN).ToList();
                int last = wrList.Count - 1;
                if (last >= 1)
                {
                    // 库的WilliamsR值域为-100~0，换算为通达信口径WR = -WilliamsR（值域0~100）
                    var w1 = wrList[last].WilliamsR;
                    var w2 = wrList[last - 1].WilliamsR;
                    wr1 = w1.HasValue ? -w1.Value : (double?)null;
                    wr2 = w2.HasValue ? -w2.Value : (double?)null;
                }
            }

            // 绘制WR指标
            if (wr1.HasValue) Plot("sub0", "WR", PlotType.LINE, wr1);
            Plot("sub0", "Oversold", PlotType.XLINE, oversold);
            Plot("sub0", "Overbought", PlotType.XLINE, overbought);
            Plot("sub0", "Mid", PlotType.XLINE, midLine);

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

            if (signalMode == 1)
            {
                // 模式1：中轴穿越：WR下穿中轴线做多，WR上穿中轴线做空
                buySignal = CrossesBelow(wr1, wr2, midLine, midLine);
                sellSignal = CrossesAbove(wr1, wr2, midLine, midLine);
                exitLong = sellSignal;
                exitShort = buySignal;
            }
            else
            {
                // 模式0：离开超买超卖区反转：WR从超卖区回落跌破超卖线做多，WR从超买区回升突破超买线做空
                buySignal = CrossesBelow(wr1, wr2, oversold, oversold);
                sellSignal = CrossesAbove(wr1, wr2, overbought, overbought);
                exitLong = sellSignal;
                exitShort = buySignal;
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
        private static bool CrossesAbove(double? aCur, double? aPrev, double? bCur, double? bPrev)
        {
            if (!aCur.HasValue || !aPrev.HasValue || !bCur.HasValue || !bPrev.HasValue) return false;
            return aPrev.Value <= bPrev.Value && aCur.Value > bCur.Value;
        }

        /// <summary>
        /// 下穿判断：上一根 a>=b 且当前 a<b；任一值为null(预热期)时返回false
        /// </summary>
        private static bool CrossesBelow(double? aCur, double? aPrev, double? bCur, double? bPrev)
        {
            if (!aCur.HasValue || !aPrev.HasValue || !bCur.HasValue || !bPrev.HasValue) return false;
            return aPrev.Value >= bPrev.Value && aCur.Value < bCur.Value;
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
