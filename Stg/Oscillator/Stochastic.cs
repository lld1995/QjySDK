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
    /// 标准Stochastic交易策略（随机指标 KD）
    /// 策略逻辑：
    /// - 模式0(KD交叉)：%K上穿%D做多，%K下穿%D做空
    /// - 模式1(超买超卖区内交叉)：超卖区(%K<超卖线)内金叉做多；超买区(%K>超买线)内死叉做空
    /// - 模式2(离开超买超卖区)：%K上穿超卖线(离开超卖区)做多；%K下穿超买线(离开超买区)做空
    /// 指标口径：Skender.Stock.Indicators 的 GetStoch，即国际通用的Stochastic(K,D)，不是KDJ：
    ///          RSV = (收盘价-N日最低价)/(N日最高价-N日最低价)*100
    ///          %K = RSV的slowing日简单平均(SMA)；%D = %K的dPeriod日简单平均(SMA)
    ///          注意：国内KDJ用递归平滑(SMA(X,N,1))，与本指标口径不同，KDJ另有单独策略。
    /// </summary>
    public class Stochastic : StgBase
    {
        public Stochastic()
        {
        }

        public Stochastic(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // Stochastic参数
            sd.ArgDic["kPeriod"] = 14;              // RSV计算周期
            sd.ArgDic["slowing"] = 3;               // %K的SMA平滑周期
            sd.ArgDic["dPeriod"] = 3;               // %D信号线的SMA平滑周期
            sd.ArgDic["overbought"] = 80;           // 超买线
            sd.ArgDic["oversold"] = 20;             // 超卖线
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["kPeriod"] = new ArgDesc() { Text = "K周期", Explain = "RSV计算周期，通常为14", Type = "number" };
            sd.ArgDescDic["slowing"] = new ArgDesc() { Text = "K线平滑周期", Explain = "%K的SMA平滑周期，通常为3", Type = "number" };
            sd.ArgDescDic["dPeriod"] = new ArgDesc() { Text = "D周期", Explain = "%D信号线的SMA平滑周期，通常为3", Type = "number" };
            sd.ArgDescDic["overbought"] = new ArgDesc() { Text = "超买线", Explain = "超买区域阈值，通常为80", Type = "number" };
            sd.ArgDescDic["oversold"] = new ArgDesc() { Text = "超卖线", Explain = "超卖区域阈值，通常为20", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:KD交叉|1:超买超卖区内交叉|2:离开超买超卖区", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // Stochastic颜色配置
            sd.ColorDic["sub0-K"] = "#2196F3";
            sd.ColorDic["sub0-D"] = "#F0B90B";
            sd.ColorDic["sub0-Overbought"] = "#F6465D";
            sd.ColorDic["sub0-Oversold"] = "#0ECB81";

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

            int kPeriod = Convert.ToInt32(ArgDic["kPeriod"]);
            int slowing = Convert.ToInt32(ArgDic["slowing"]);
            int dPeriod = Convert.ToInt32(ArgDic["dPeriod"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);
            double overbought = Convert.ToDouble(ArgDic["overbought"]);
            double oversold = Convert.ToDouble(ArgDic["oversold"]);

            var q = tu.QuoteList.Last();

            // 计算Stochastic指标：当前K线和上一根K线的%K、%D，数据不足(预热期)时为null
            double? k1 = null;
            double? d1 = null;
            double? k2 = null;
            double? d2 = null;
            if (kPeriod > 0 && slowing > 0 && dPeriod > 0)
            {
                var stochList = tu.QuoteList.GetStoch(kPeriod, slowing, dPeriod).ToList();
                int last = stochList.Count - 1;
                if (last >= 1)
                {
                    k1 = stochList[last].Oscillator;
                    d1 = stochList[last].Signal;
                    k2 = stochList[last - 1].Oscillator;
                    d2 = stochList[last - 1].Signal;
                }
            }

            // 绘制Stochastic指标
            if (k1.HasValue) Plot("sub0", "K", PlotType.LINE, k1);
            if (d1.HasValue) Plot("sub0", "D", PlotType.LINE, d1);
            Plot("sub0", "Overbought", PlotType.XLINE, overbought);
            Plot("sub0", "Oversold", PlotType.XLINE, oversold);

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
                // 模式1：超买超卖区内交叉：超卖区金叉做多，超买区死叉做空
                buySignal = CrossesAbove(k1, k2, d1, d2) && k1 < oversold;
                sellSignal = CrossesBelow(k1, k2, d1, d2) && k1 > overbought;
                exitLong = sellSignal;
                exitShort = buySignal;
            }
            else if (signalMode == 2)
            {
                // 模式2：离开超买超卖区：%K上穿超卖线做多，%K下穿超买线做空
                buySignal = CrossesAbove(k1, k2, oversold, oversold);
                sellSignal = CrossesBelow(k1, k2, overbought, overbought);
                exitLong = sellSignal;
                exitShort = buySignal;
            }
            else
            {
                // 模式0：KD交叉：%K上穿%D做多，%K下穿%D做空
                buySignal = CrossesAbove(k1, k2, d1, d2);
                sellSignal = CrossesBelow(k1, k2, d1, d2);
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
