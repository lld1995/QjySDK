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
    /// 标准VWAP交易策略（成交量加权平均价）
    /// 策略逻辑：
    /// - 价格穿越：收盘价上穿VWAP做多、下穿VWAP做空
    /// - 轨道均值回归：收盘价下穿下轨(VWAP-标准差×倍数)做多；上穿上轨(VWAP+标准差×倍数)做空
    /// 指标口径：典型价格 TP = (最高价+最低价+收盘价)/3（库内无VWAP，见 CalcVwap 自行计算）
    ///          VWAP = Σ(TP×成交量)/Σ成交量；成交量加权方差 = Σ(TP²×成交量)/Σ成交量 − VWAP²，标准差为其平方根
    ///          上下轨 = VWAP ± 标准差×带宽倍数（倍数为0时不启用轨道）
    ///          锚定方式：日内周期按交易日重置累计，日线及以上用滚动周期
    /// </summary>
    public class VWAP : StgBase
    {
        public VWAP()
        {
        }

        public VWAP(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // VWAP参数
            sd.ArgDic["period"] = 20;               // 滚动周期
            sd.ArgDic["bandMultiplier"] = 1.0m;     // 标准差带宽倍数
            sd.ArgDic["minBars"] = 3;               // 按交易日锚定时的最少K线数
            sd.ArgDic["anchorMode"] = 0;            // 锚定方式
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period"] = new ArgDesc() { Text = "滚动周期", Explain = "滚动锚定时的VWAP周期，通常为20（自动模式下日线及以上也用该周期）", Type = "number" };
            sd.ArgDescDic["bandMultiplier"] = new ArgDesc() { Text = "标准差带宽", Explain = "上下轨道 = VWAP ± 成交量加权标准差 × 该倍数，0为不启用轨道", Type = "number" };
            sd.ArgDescDic["minBars"] = new ArgDesc() { Text = "最少K线数", Explain = "按交易日锚定时，当日K线数达到该值后才产生信号，通常为3", Type = "number" };
            sd.ArgDescDic["anchorMode"] = new ArgDesc() { Text = "锚定方式", Explain = "自动：日内周期按交易日重置，日线及以上用滚动周期", Options = "0:自动|1:按交易日|2:滚动周期", Type = "select" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:价格穿越VWAP|1:轨道均值回归", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 0;

            // VWAP颜色配置：画在主图K线图上
            sd.ColorDic["main-VWAP"] = "#2196F3";
            sd.ColorDic["main-VWAP_Upper"] = "#F6465D";
            sd.ColorDic["main-VWAP_Lower"] = "#0ECB81";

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
            double bandMultiplier = Convert.ToDouble(ArgDic["bandMultiplier"]);
            int minBars = Convert.ToInt32(ArgDic["minBars"]);
            int anchorMode = Convert.ToInt32(ArgDic["anchorMode"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);

            var q = tu.QuoteList.Last();

            // 锚定方式：1按交易日、2滚动周期、0自动(日内周期按交易日，日线及以上用滚动周期)
            bool byDay;
            if (anchorMode == 1)
            {
                byDay = true;
            }
            else if (anchorMode == 2)
            {
                byDay = false;
            }
            else
            {
                byDay = (int)period < (int)Period.TIME_1D;
            }

            // 计算VWAP指标：当前K线和上一根K线的值，未就绪(预热/无成交量)时为null
            double? close1 = (double)q.Close;
            double? close2 = null;
            if (tu.QuoteList.Count >= 2)
            {
                close2 = (double)tu.QuoteList[tu.QuoteList.Count - 2].Close;
            }
            CalcVwap(tu.QuoteList, periodN, minBars, bandMultiplier, byDay,
                out var vwap2, out var upper2, out var lower2,
                out var vwap1, out var upper1, out var lower1);

            // 绘制VWAP指标（未就绪时不画）
            if (vwap1.HasValue) Plot("main", "VWAP", PlotType.LINE, vwap1);
            if (bandMultiplier > 0)
            {
                if (upper1.HasValue) Plot("main", "VWAP_Upper", PlotType.LINE, upper1);
                if (lower1.HasValue) Plot("main", "VWAP_Lower", PlotType.LINE, lower1);
            }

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
                // 轨道均值回归模式：收盘价下穿下轨做多(超卖回归)，上穿上轨做空(超买回归)；需启用轨道(bandMultiplier>0)
                if (bandMultiplier > 0)
                {
                    buySignal = CrossesBelow(close2, lower2, close1, lower1);
                    sellSignal = CrossesAbove(close2, upper2, close1, upper1);
                    exitLong = sellSignal;
                    exitShort = buySignal;
                }
            }
            else
            {
                // 价格穿越模式：收盘价上穿VWAP做多，下穿VWAP做空
                buySignal = CrossesAbove(close2, vwap2, close1, vwap1);
                sellSignal = CrossesBelow(close2, vwap2, close1, vwap1);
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
        /// 标准VWAP（成交量加权平均价）：
        ///   典型价格 TP = (最高价 + 最低价 + 收盘价) / 3
        ///   VWAP = Σ(TP×成交量) / Σ成交量
        ///   成交量加权方差 = Σ(TP²×成交量)/Σ成交量 − VWAP²（小于0按0），标准差为其平方根
        ///   上下轨 = VWAP ± 标准差 × bandMultiplier（bandMultiplier<=0 时上下轨为null）
        /// 按交易日锚定(byDay=true)：Date 的日期部分变化时重置累计量；当日K线数不足minBars或累计成交量为0时该根为null。
        /// 滚动周期锚定(byDay=false)：每根取最近 period 根计算；周期<=0或K线数不足 period 时全部为null。
        /// 输出最近两根的 VWAP 与上下轨。
        /// </summary>
        private static void CalcVwap(List<SkQuote> quotes, int period, int minBars, double bandMultiplier, bool byDay,
            out double? vwapPrev, out double? upperPrev, out double? lowerPrev,
            out double? vwap, out double? upper, out double? lower)
        {
            vwapPrev = null;
            upperPrev = null;
            lowerPrev = null;
            vwap = null;
            upper = null;
            lower = null;
            if (quotes.Count == 0) return;
            if (!byDay && (period <= 0 || quotes.Count < period)) return;

            if (byDay)
            {
                // 按交易日锚定：日期变化时重置累计量
                DateTime curDay = quotes[0].Date.Date;
                double cumPV = 0;
                double cumV = 0;
                double cumTP2V = 0;
                int dayBars = 0;
                for (int i = 0; i < quotes.Count; i++)
                {
                    var b = quotes[i];
                    if (b.Date.Date != curDay)
                    {
                        curDay = b.Date.Date;
                        cumPV = 0;
                        cumV = 0;
                        cumTP2V = 0;
                        dayBars = 0;
                    }

                    double tp = (double)((b.High + b.Low + b.Close) / 3m);
                    double v = (double)b.Volume;
                    cumPV += tp * v;
                    cumV += v;
                    cumTP2V += tp * tp * v;
                    dayBars++;

                    vwapPrev = vwap;
                    upperPrev = upper;
                    lowerPrev = lower;
                    if (cumV > 0 && dayBars >= minBars)
                    {
                        double vw = cumPV / cumV;
                        double variance = cumTP2V / cumV - vw * vw;
                        if (variance < 0) variance = 0;
                        double std = Math.Sqrt(variance);
                        vwap = vw;
                        upper = bandMultiplier > 0 ? vw + bandMultiplier * std : (double?)null;
                        lower = bandMultiplier > 0 ? vw - bandMultiplier * std : (double?)null;
                    }
                    else
                    {
                        vwap = null;
                        upper = null;
                        lower = null;
                    }
                }
            }
            else
            {
                // 滚动周期锚定：每根K线取最近 period 根重新累计
                for (int i = period - 1; i < quotes.Count; i++)
                {
                    double cumPV = 0;
                    double cumV = 0;
                    double cumTP2V = 0;
                    for (int j = i - period + 1; j <= i; j++)
                    {
                        var b = quotes[j];
                        double tp = (double)((b.High + b.Low + b.Close) / 3m);
                        double v = (double)b.Volume;
                        cumPV += tp * v;
                        cumV += v;
                        cumTP2V += tp * tp * v;
                    }

                    vwapPrev = vwap;
                    upperPrev = upper;
                    lowerPrev = lower;
                    if (cumV > 0)
                    {
                        double vw = cumPV / cumV;
                        double variance = cumTP2V / cumV - vw * vw;
                        if (variance < 0) variance = 0;
                        double std = Math.Sqrt(variance);
                        vwap = vw;
                        upper = bandMultiplier > 0 ? vw + bandMultiplier * std : (double?)null;
                        lower = bandMultiplier > 0 ? vw - bandMultiplier * std : (double?)null;
                    }
                    else
                    {
                        vwap = null;
                        upper = null;
                        lower = null;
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
