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
    /// 标准ARBR交易策略（人气意愿指标）
    /// 策略逻辑：
    /// - AR反转模式：AR从低位区向上突破AR下限做多、从高位区向下跌破AR上限做空
    /// - BR反转模式：BR从低位区向上突破BR下限做多、从高位区向下跌破BR上限做空
    /// 指标口径（通达信，N日）：AR = Σ(最高价-开盘价) / Σ(开盘价-最低价) × 100
    ///          BR = Σ(max(0,最高价-前一日收盘价)) / Σ(max(0,前一日收盘价-最低价)) × 100
    ///          分母为0时沿用上一根的值，首根取中性值100
    ///          BR依赖前一日收盘价，故从第N+1根K线开始有值（见 CalcArbr）
    /// </summary>
    public class ARBR : StgBase
    {
        public ARBR()
        {
        }

        public ARBR(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // ARBR参数
            sd.ArgDic["period"] = 26;               // ARBR统计周期
            sd.ArgDic["arLower"] = 60;              // AR下限
            sd.ArgDic["arUpper"] = 180;             // AR上限
            sd.ArgDic["brLower"] = 40;              // BR下限
            sd.ArgDic["brUpper"] = 300;             // BR上限
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period"] = new ArgDesc() { Text = "ARBR周期", Explain = "AR、BR统计的周期，通常为26", Type = "number" };
            sd.ArgDescDic["arLower"] = new ArgDesc() { Text = "AR下限", Explain = "AR低于该值为人气低迷，AR向上突破该值时做多", Type = "number" };
            sd.ArgDescDic["arUpper"] = new ArgDesc() { Text = "AR上限", Explain = "AR高于该值为人气过热，AR向下跌破该值时做空", Type = "number" };
            sd.ArgDescDic["brLower"] = new ArgDesc() { Text = "BR下限", Explain = "BR低于该值为意愿极弱，BR向上突破该值时做多", Type = "number" };
            sd.ArgDescDic["brUpper"] = new ArgDesc() { Text = "BR上限", Explain = "BR高于该值为意愿过强，BR向下跌破该值时做空", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "用哪条线的阈值产生信号", Options = "0:AR反转|1:BR反转", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // ARBR颜色配置
            sd.ColorDic["sub0-AR"] = "#2196F3";
            sd.ColorDic["sub0-BR"] = "#F0B90B";
            sd.ColorDic["sub0-Lower"] = "#0ECB81";
            sd.ColorDic["sub0-Upper"] = "#F6465D";

            // 中值线配置
            sd.MidValDic["sub0"] = 100;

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
            double arLower = Convert.ToDouble(ArgDic["arLower"]);
            double arUpper = Convert.ToDouble(ArgDic["arUpper"]);
            double brLower = Convert.ToDouble(ArgDic["brLower"]);
            double brUpper = Convert.ToDouble(ArgDic["brUpper"]);

            var q = tu.QuoteList.Last();

            // 计算ARBR指标：当前K线和上一根K线的值，数据不足(预热期)时为null
            double? ar1 = null;
            double? ar2 = null;
            double? br1 = null;
            double? br2 = null;
            if (periodN > 0)
            {
                CalcArbr(tu.QuoteList, periodN, out ar2, out ar1, out br2, out br1);
            }

            // 绘制ARBR指标：阈值线跟随当前信号模式（模式0用AR阈值，模式1用BR阈值）
            double lower = signalMode == 0 ? arLower : brLower;
            double upper = signalMode == 0 ? arUpper : brUpper;
            if (ar1.HasValue) Plot("sub0", "AR", PlotType.LINE, ar1);
            if (br1.HasValue) Plot("sub0", "BR", PlotType.LINE, br1);
            Plot("sub0", "Lower", PlotType.XLINE, lower);
            Plot("sub0", "Upper", PlotType.XLINE, upper);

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
                // 模式1：BR反转，BR上穿BR下限做多、BR下穿BR上限做空
                buySignal = CrossesAbove(br2, br1, brLower, brLower);
                sellSignal = CrossesBelow(br2, br1, brUpper, brUpper);
                exitLong = sellSignal;
                exitShort = buySignal;
            }
            else
            {
                // 模式0：AR反转，AR上穿AR下限做多、AR下穿AR上限做空
                buySignal = CrossesAbove(ar2, ar1, arLower, arLower);
                sellSignal = CrossesBelow(ar2, ar1, arUpper, arUpper);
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
        /// 标准ARBR（通达信口径）：
        ///   AR = N日Σ(最高价-开盘价) / N日Σ(开盘价-最低价) × 100
        ///   BR = N日Σ(max(0,最高价-前收盘)) / N日Σ(max(0,前收盘-最低价)) × 100
        /// BR依赖前一日收盘价，故从下标n开始有值；分母为0时沿用上一根的值（首根取100）。
        /// 输出最近两根的AR、BR值，数据不足时为null。
        /// </summary>
        private static void CalcArbr(List<SkQuote> quotes, int n,
            out double? arPrev, out double? arLast, out double? brPrev, out double? brLast)
        {
            arPrev = null;
            arLast = null;
            brPrev = null;
            brLast = null;
            if (n <= 0 || quotes.Count < n + 1) return;

            double arUp = 0;
            double arDn = 0;
            double brUp = 0;
            double brDn = 0;
            double? prevAr = null;
            double? prevBr = null;

            // 初始窗口：下标1..N的K线（BR需要与前一日收盘价比较）
            for (int j = 1; j <= n; j++)
            {
                AddArbrBar(quotes, j, ref arUp, ref arDn, ref brUp, ref brDn);
            }

            for (int i = n; i < quotes.Count; i++)
            {
                if (i > n)
                {
                    // 窗口右移一根：计入新K线i，剔除旧K线i-n
                    AddArbrBar(quotes, i, ref arUp, ref arDn, ref brUp, ref brDn);
                    RemoveArbrBar(quotes, i - n, ref arUp, ref arDn, ref brUp, ref brDn);
                }

                // 分母为0时沿用上一根的值，首根取中性值100
                double curAr = arDn > 0 ? arUp / arDn * 100d : (prevAr.HasValue ? prevAr.Value : 100d);
                double curBr = brDn > 0 ? brUp / brDn * 100d : (prevBr.HasValue ? prevBr.Value : 100d);

                arPrev = prevAr;
                brPrev = prevBr;
                prevAr = curAr;
                prevBr = curBr;
            }

            arLast = prevAr;
            brLast = prevBr;
        }

        /// <summary>
        /// 把第i根K线的AR、BR分量累加进滚动和（BR需要第i-1根收盘价，i>=1）
        /// </summary>
        private static void AddArbrBar(List<SkQuote> quotes, int i, ref double arUp, ref double arDn, ref double brUp, ref double brDn)
        {
            arUp += (double)(quotes[i].High - quotes[i].Open);
            arDn += (double)(quotes[i].Open - quotes[i].Low);
            double prevClose = (double)quotes[i - 1].Close;
            brUp += Math.Max(0d, (double)quotes[i].High - prevClose);
            brDn += Math.Max(0d, prevClose - (double)quotes[i].Low);
        }

        /// <summary>
        /// 把滑出窗口的第i根K线的AR、BR分量从滚动和剔除（与AddArbrBar对称）
        /// </summary>
        private static void RemoveArbrBar(List<SkQuote> quotes, int i, ref double arUp, ref double arDn, ref double brUp, ref double brDn)
        {
            arUp -= (double)(quotes[i].High - quotes[i].Open);
            arDn -= (double)(quotes[i].Open - quotes[i].Low);
            double prevClose = (double)quotes[i - 1].Close;
            brUp -= Math.Max(0d, (double)quotes[i].High - prevClose);
            brDn -= Math.Max(0d, prevClose - (double)quotes[i].Low);
        }

        /// <summary>
        /// 上穿判断：上一根a<=b且当前a>b；任一值为null时返回false
        /// </summary>
        private static bool CrossesAbove(double? aPrev, double? aLast, double? bPrev, double? bLast)
        {
            if (!aPrev.HasValue || !aLast.HasValue || !bPrev.HasValue || !bLast.HasValue) return false;
            return aPrev.Value <= bPrev.Value && aLast.Value > bLast.Value;
        }

        /// <summary>
        /// 下穿判断：上一根a>=b且当前a<b；任一值为null时返回false
        /// </summary>
        private static bool CrossesBelow(double? aPrev, double? aLast, double? bPrev, double? bLast)
        {
            if (!aPrev.HasValue || !aLast.HasValue || !bPrev.HasValue || !bLast.HasValue) return false;
            return aPrev.Value >= bPrev.Value && aLast.Value < bLast.Value;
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
