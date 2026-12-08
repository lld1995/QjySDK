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
    /// 标准VOL交易策略（成交量量价配合）
    /// 策略逻辑：
    /// - 放量突破模式：放量(成交量>=短期均量×放量倍数)且收盘价突破前N根最高价做多、跌破前N根最低价做空
    /// - 均量交叉模式：短期均量上穿长期均量且收盘价上涨做多、短期均量下穿长期均量且收盘价下跌做空
    /// 指标口径：MAVOL5/MAVOL10为成交量的简单移动平均（周期可调，用手写滚动累加计算）
    ///          前N根最高/最低价为不含当前K线的回看窗口（见 GetPrevHigh/GetPrevLow）
    /// </summary>
    public class VOL : StgBase
    {
        public VOL()
        {
        }

        public VOL(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // VOL参数
            sd.ArgDic["maPeriod"] = 5;              // 短期均量周期
            sd.ArgDic["longPeriod"] = 10;           // 长期均量周期
            sd.ArgDic["volumeRatio"] = 2.0m;        // 放量倍数
            sd.ArgDic["breakoutPeriod"] = 20;       // 突破回看周期
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["maPeriod"] = new ArgDesc() { Text = "短期均量周期", Explain = "短期成交量均线周期，通常为5", Type = "number" };
            sd.ArgDescDic["longPeriod"] = new ArgDesc() { Text = "长期均量周期", Explain = "长期成交量均线周期，通常为10", Type = "number" };
            sd.ArgDescDic["volumeRatio"] = new ArgDesc() { Text = "放量倍数", Explain = "成交量达到短期均量的该倍数才算放量，通常为2", Type = "number" };
            sd.ArgDescDic["breakoutPeriod"] = new ArgDesc() { Text = "突破周期", Explain = "创新高/新低所回看的周期，通常为20", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:放量突破|1:均量交叉", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // VOL颜色配置
            sd.ColorDic["sub0-VOL"] = "#7E57C2";
            sd.ColorDic["sub0-MAVOL5"] = "#F0B90B";
            sd.ColorDic["sub0-MAVOL10"] = "#2196F3";

            // 中值线配置
            sd.MidValDic["sub0"] = 0;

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

            int maPeriod = Convert.ToInt32(ArgDic["maPeriod"]);
            int longPeriod = Convert.ToInt32(ArgDic["longPeriod"]);
            int breakoutPeriod = Convert.ToInt32(ArgDic["breakoutPeriod"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);
            double volumeRatio = Convert.ToDouble(ArgDic["volumeRatio"]);

            var q = tu.QuoteList.Last();

            // 计算均量指标：当前K线和上一根K线的值，数据不足(预热期)时为null
            double? maVol5_1 = null;
            double? maVol5_2 = null;
            double? maVol10_1 = null;
            double? maVol10_2 = null;
            if (maPeriod > 0)
            {
                CalcMaVol(tu.QuoteList, maPeriod, longPeriod, out maVol5_2, out maVol5_1, out maVol10_2, out maVol10_1);
            }

            // 绘制VOL指标
            Plot("sub0", "VOL", PlotType.RECTANGLE, (double)q.Volume);
            if (maVol5_1.HasValue) Plot("sub0", "MAVOL5", PlotType.LINE, maVol5_1);
            if (maVol10_1.HasValue) Plot("sub0", "MAVOL10", PlotType.LINE, maVol10_1);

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
                // 模式1：均量交叉，短期均量上穿长期均量且收涨做多、下穿且收跌做空
                decimal? prevClose = tu.QuoteList.Count >= 2 ? tu.QuoteList[tu.QuoteList.Count - 2].Close : (decimal?)null;
                buySignal = CrossesAbove(maVol5_2, maVol5_1, maVol10_2, maVol10_1) && prevClose.HasValue && q.Close > prevClose.Value;
                sellSignal = CrossesBelow(maVol5_2, maVol5_1, maVol10_2, maVol10_1) && prevClose.HasValue && q.Close < prevClose.Value;
                exitLong = sellSignal;
                exitShort = buySignal;
            }
            else
            {
                // 模式0：放量突破，放量且收盘价高于前N根最高价做多、放量且收盘价低于前N根最低价做空
                bool heavyVolume = maVol5_1.HasValue && (double)q.Volume >= maVol5_1.Value * volumeRatio;
                decimal? prevHigh = GetPrevHigh(tu.QuoteList, breakoutPeriod);
                decimal? prevLow = GetPrevLow(tu.QuoteList, breakoutPeriod);
                buySignal = heavyVolume && prevHigh.HasValue && q.Close > prevHigh.Value;
                sellSignal = heavyVolume && prevLow.HasValue && q.Close < prevLow.Value;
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
        /// 成交量的简单移动平均（手写滚动累加）：
        ///   MAVOL短 = 最近shortN根成交量的简单平均，MAVOL长 = 最近longN根成交量的简单平均
        /// 窗口内K线数不足时该处为null。输出最近两根的短、长期均量值。
        /// </summary>
        private static void CalcMaVol(List<SkQuote> quotes, int shortN, int longN,
            out double? maShortPrev, out double? maShortLast, out double? maLongPrev, out double? maLongLast)
        {
            maShortPrev = null;
            maShortLast = null;
            maLongPrev = null;
            maLongLast = null;
            if (shortN <= 0 || longN <= 0) return;

            double shortSum = 0;
            double longSum = 0;
            for (int i = 0; i < quotes.Count; i++)
            {
                double vol = (double)quotes[i].Volume;
                shortSum += vol;
                longSum += vol;

                // 窗口右移一根：剔除滑出窗口的旧K线成交量
                if (i >= shortN) shortSum -= (double)quotes[i - shortN].Volume;
                if (i >= longN) longSum -= (double)quotes[i - longN].Volume;

                maShortPrev = maShortLast;
                maLongPrev = maLongLast;
                maShortLast = i >= shortN - 1 ? shortSum / shortN : (double?)null;
                maLongLast = i >= longN - 1 ? longSum / longN : (double?)null;
            }
        }

        /// <summary>
        /// 取当前K线之前count根内的最高价（不含当前K线）；K线数不足时为null
        /// </summary>
        private static decimal? GetPrevHigh(List<SkQuote> quotes, int count)
        {
            if (count <= 0 || quotes.Count < count + 1) return null;
            decimal hh = quotes[quotes.Count - 2].High;
            for (int j = quotes.Count - 3; j >= quotes.Count - 1 - count; j--)
            {
                if (quotes[j].High > hh) hh = quotes[j].High;
            }
            return hh;
        }

        /// <summary>
        /// 取当前K线之前count根内的最低价（不含当前K线）；K线数不足时为null
        /// </summary>
        private static decimal? GetPrevLow(List<SkQuote> quotes, int count)
        {
            if (count <= 0 || quotes.Count < count + 1) return null;
            decimal ll = quotes[quotes.Count - 2].Low;
            for (int j = quotes.Count - 3; j >= quotes.Count - 1 - count; j--)
            {
                if (quotes[j].Low < ll) ll = quotes[j].Low;
            }
            return ll;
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
