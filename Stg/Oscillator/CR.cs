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
    /// 标准CR交易策略（中间意愿指标）
    /// 策略逻辑：
    /// - 反转模式：CR从低位区向上突破低位阈值时做多、从高位区向下跌破高位阈值时做空
    /// - 交叉模式：CR上穿其均线(CRMA)做多、下穿其均线做空
    /// 指标口径（通达信，N日）：昨中价MID = (前一日最高价+前一日最低价)/2
    ///          CR = Σ(max(0,最高价-MID)) / Σ(max(0,MID-最低价)) × 100
    ///          CRMA = CR的M日简单平均
    ///          分母为0时CR沿用上一根的值，首根取中性值100
    ///          每根K线的MID依赖前一日高低价，故从第N+1根K线开始有值（见 CalcCr）
    /// </summary>
    public class CR : StgBase
    {
        public CR()
        {
        }

        public CR(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // CR参数
            sd.ArgDic["period"] = 26;               // CR统计周期
            sd.ArgDic["maPeriod"] = 10;             // CR均线周期
            sd.ArgDic["lower"] = 40;                // 低位阈值
            sd.ArgDic["upper"] = 300;               // 高位阈值
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period"] = new ArgDesc() { Text = "CR周期", Explain = "CR统计的周期，通常为26", Type = "number" };
            sd.ArgDescDic["maPeriod"] = new ArgDesc() { Text = "均线周期", Explain = "CR均线的周期，通常为10", Type = "number" };
            sd.ArgDescDic["lower"] = new ArgDesc() { Text = "低位阈值", Explain = "CR低于该值为弱势区，CR向上突破该值时做多", Type = "number" };
            sd.ArgDescDic["upper"] = new ArgDesc() { Text = "高位阈值", Explain = "CR高于该值为强势过热区，CR向下跌破该值时做空", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:离开低位高位区反转|1:CR与其均线交叉", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // CR颜色配置
            sd.ColorDic["sub0-CR"] = "#2196F3";
            sd.ColorDic["sub0-CRMA"] = "#F0B90B";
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
            int maPeriodN = Convert.ToInt32(ArgDic["maPeriod"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);
            double lower = Convert.ToDouble(ArgDic["lower"]);
            double upper = Convert.ToDouble(ArgDic["upper"]);

            var q = tu.QuoteList.Last();

            // 计算CR指标：当前K线和上一根K线的值，数据不足(预热期)时为null
            double? cr1 = null;
            double? cr2 = null;
            double? crma1 = null;
            double? crma2 = null;
            if (periodN > 0)
            {
                CalcCr(tu.QuoteList, periodN, maPeriodN, out cr2, out cr1, out crma2, out crma1);
            }

            // 绘制CR指标
            if (cr1.HasValue) Plot("sub0", "CR", PlotType.LINE, cr1);
            if (crma1.HasValue) Plot("sub0", "CRMA", PlotType.LINE, crma1);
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
                // 模式1：CR与其均线交叉，CR上穿CRMA做多、CR下穿CRMA做空
                buySignal = CrossesAbove(cr2, cr1, crma2, crma1);
                sellSignal = CrossesBelow(cr2, cr1, crma2, crma1);
                exitLong = sellSignal;
                exitShort = buySignal;
            }
            else
            {
                // 模式0：离开低位高位区反转，CR上穿低位阈值做多、CR下穿高位阈值做空
                buySignal = CrossesAbove(cr2, cr1, lower, lower);
                sellSignal = CrossesBelow(cr2, cr1, upper, upper);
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
        /// 标准CR（通达信口径）：
        ///   昨中价MID = (前一日最高价+前一日最低价)/2
        ///   CR = N日Σ(max(0,最高价-MID)) / N日Σ(max(0,MID-最低价)) × 100
        ///   CRMA = CR的M日简单平均
        /// 每根K线的MID依赖前一日高低价，故从下标n开始有值；分母为0时CR沿用上一根的值（首根取100）。
        /// 输出最近两根的CR、CRMA值，数据不足时为null。
        /// </summary>
        private static void CalcCr(List<SkQuote> quotes, int n, int m,
            out double? crPrev, out double? crLast, out double? crmaPrev, out double? crmaLast)
        {
            crPrev = null;
            crLast = null;
            crmaPrev = null;
            crmaLast = null;
            if (n <= 0 || m <= 0 || quotes.Count < n + 1) return;

            double upSum = 0;
            double dnSum = 0;
            double? cr = null;
            double maSum = 0;
            var maWindow = new Queue<double>();

            // 初始窗口：下标1..N的K线（每根K线的MID用前一日高低价）
            for (int j = 1; j <= n; j++)
            {
                AddCrBar(quotes, j, ref upSum, ref dnSum);
            }

            for (int i = n; i < quotes.Count; i++)
            {
                if (i > n)
                {
                    // 窗口右移一根：计入新K线i，剔除旧K线i-n
                    AddCrBar(quotes, i, ref upSum, ref dnSum);
                    RemoveCrBar(quotes, i - n, ref upSum, ref dnSum);
                }

                // 分母为0时沿用上一根CR，首根取中性值100
                double cur = dnSum > 0 ? upSum / dnSum * 100d : (cr.HasValue ? cr.Value : 100d);

                crPrev = cr;
                cr = cur;

                // CR均线：最近M根CR的滚动简单平均，不足M根时为null
                crmaPrev = crmaLast;
                maSum += cur;
                maWindow.Enqueue(cur);
                if (maWindow.Count > m)
                {
                    maSum -= maWindow.Dequeue();
                }
                crmaLast = maWindow.Count >= m ? maSum / m : (double?)null;
            }

            crLast = cr;
        }

        /// <summary>
        /// 把第i根K线的CR分量累加进滚动和（昨中价MID用第i-1根高低价，i>=1）
        /// </summary>
        private static void AddCrBar(List<SkQuote> quotes, int i, ref double upSum, ref double dnSum)
        {
            double mid = (double)(quotes[i - 1].High + quotes[i - 1].Low) / 2d;
            upSum += Math.Max(0d, (double)quotes[i].High - mid);
            dnSum += Math.Max(0d, mid - (double)quotes[i].Low);
        }

        /// <summary>
        /// 把滑出窗口的第i根K线的CR分量从滚动和剔除（与AddCrBar对称）
        /// </summary>
        private static void RemoveCrBar(List<SkQuote> quotes, int i, ref double upSum, ref double dnSum)
        {
            double mid = (double)(quotes[i - 1].High + quotes[i - 1].Low) / 2d;
            upSum -= Math.Max(0d, (double)quotes[i].High - mid);
            dnSum -= Math.Max(0d, mid - (double)quotes[i].Low);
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
