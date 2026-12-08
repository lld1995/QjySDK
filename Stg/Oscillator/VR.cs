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
    /// 标准VR交易策略（成交量比率）
    /// 策略逻辑：
    /// - 反转模式：VR从低位区向上突破低位阈值时做多、从高位区向下跌破高位阈值时做空
    /// - 交叉模式：VR上穿其均线(VRMA)做多、下穿其均线做空
    /// 指标口径（通达信）：VR = N日Σ(上涨日成交量+平盘日成交量/2) / N日Σ(下跌日成交量+平盘日成交量/2) × 100
    ///          上涨日：收盘价>前一日收盘价；下跌日：收盘价<前一日收盘价；平盘日：相等
    ///          VRMA = VR的M日简单平均
    ///          分母为0(窗口内无下跌日)时VR沿用上一根的值，首根取中性值100
    ///          窗口内每根K线都要与前一日收盘价比较，故从第N+1根K线开始有值（见 CalcVr）
    /// </summary>
    public class VR : StgBase
    {
        public VR()
        {
        }

        public VR(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // VR参数
            sd.ArgDic["period"] = 26;               // VR统计周期
            sd.ArgDic["signalPeriod"] = 6;          // VR均线周期
            sd.ArgDic["oversold"] = 40;             // 低位阈值
            sd.ArgDic["overbought"] = 160;          // 高位阈值
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period"] = new ArgDesc() { Text = "VR周期", Explain = "VR统计的周期，通常为26", Type = "number" };
            sd.ArgDescDic["signalPeriod"] = new ArgDesc() { Text = "均线周期", Explain = "VR均线的周期，通常为6", Type = "number" };
            sd.ArgDescDic["oversold"] = new ArgDesc() { Text = "低位阈值", Explain = "VR低于该值为成交低迷区，VR向上突破该值时做多", Type = "number" };
            sd.ArgDescDic["overbought"] = new ArgDesc() { Text = "高位阈值", Explain = "VR高于该值为过热区，VR向下跌破该值时做空", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:离开低位高位区反转|1:VR与其均线交叉", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // VR颜色配置
            sd.ColorDic["sub0-VR"] = "#2196F3";
            sd.ColorDic["sub0-VRMA"] = "#F0B90B";
            sd.ColorDic["sub0-Oversold"] = "#0ECB81";
            sd.ColorDic["sub0-Overbought"] = "#F6465D";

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
            int signalPeriodN = Convert.ToInt32(ArgDic["signalPeriod"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);
            double oversold = Convert.ToDouble(ArgDic["oversold"]);
            double overbought = Convert.ToDouble(ArgDic["overbought"]);

            var q = tu.QuoteList.Last();

            // 计算VR指标：当前K线和上一根K线的值，数据不足(预热期)时为null
            double? vr1 = null;
            double? vr2 = null;
            double? vrma1 = null;
            double? vrma2 = null;
            if (periodN > 0)
            {
                CalcVr(tu.QuoteList, periodN, signalPeriodN, out vr2, out vr1, out vrma2, out vrma1);
            }

            // 绘制VR指标
            if (vr1.HasValue) Plot("sub0", "VR", PlotType.LINE, vr1);
            if (vrma1.HasValue) Plot("sub0", "VRMA", PlotType.LINE, vrma1);
            Plot("sub0", "Oversold", PlotType.XLINE, oversold);
            Plot("sub0", "Overbought", PlotType.XLINE, overbought);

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
                // 模式1：VR与其均线交叉，VR上穿VRMA做多、VR下穿VRMA做空
                buySignal = CrossesAbove(vr2, vr1, vrma2, vrma1);
                sellSignal = CrossesBelow(vr2, vr1, vrma2, vrma1);
                exitLong = sellSignal;
                exitShort = buySignal;
            }
            else
            {
                // 模式0：离开低位高位区反转，VR上穿低位阈值做多、VR下穿高位阈值做空
                buySignal = CrossesAbove(vr2, vr1, oversold, oversold);
                sellSignal = CrossesBelow(vr2, vr1, overbought, overbought);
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
        /// 标准VR（通达信口径）：
        ///   上涨日(收盘>昨收)成交量计入分子，下跌日(收盘<昨收)成交量计入分母，平盘日成交量的一半同时计入分子分母
        ///   VR = N日Σ(涨日成交量+平盘日成交量/2) / N日Σ(跌日成交量+平盘日成交量/2) × 100
        ///   VRMA = VR的M日简单平均
        /// 窗口内每根K线都要与前一日收盘价比较，故从下标n开始有值；分母为0时VR沿用上一根的值（首根取100）。
        /// 输出最近两根的VR、VRMA值，数据不足时为null。
        /// </summary>
        private static void CalcVr(List<SkQuote> quotes, int n, int m,
            out double? vrPrev, out double? vrLast, out double? vrmaPrev, out double? vrmaLast)
        {
            vrPrev = null;
            vrLast = null;
            vrmaPrev = null;
            vrmaLast = null;
            if (n <= 0 || m <= 0 || quotes.Count < n + 1) return;

            double upSum = 0;
            double dnSum = 0;
            double? vr = null;
            double maSum = 0;
            var maWindow = new Queue<double>();

            // 初始窗口：下标1..N的K线（每根K线与前一日收盘价比较）
            for (int j = 1; j <= n; j++)
            {
                AddVrVolume(quotes, j, ref upSum, ref dnSum);
            }

            for (int i = n; i < quotes.Count; i++)
            {
                if (i > n)
                {
                    // 窗口右移一根：计入新K线i，剔除旧K线i-n
                    AddVrVolume(quotes, i, ref upSum, ref dnSum);
                    RemoveVrVolume(quotes, i - n, ref upSum, ref dnSum);
                }

                // 分母为0(窗口内无下跌日)时沿用上一根VR，首根取中性值100
                double cur = dnSum > 0 ? upSum / dnSum * 100d : (vr.HasValue ? vr.Value : 100d);

                vrPrev = vr;
                vr = cur;

                // VR均线：最近M根VR的滚动简单平均，不足M根时为null
                vrmaPrev = vrmaLast;
                maSum += cur;
                maWindow.Enqueue(cur);
                if (maWindow.Count > m)
                {
                    maSum -= maWindow.Dequeue();
                }
                vrmaLast = maWindow.Count >= m ? maSum / m : (double?)null;
            }

            vrLast = vr;
        }

        /// <summary>
        /// 把第i根K线按涨跌分类的成交量累加进滚动和：涨日计入分子、跌日计入分母、平盘日各计一半（需要第i-1根收盘价，i>=1）
        /// </summary>
        private static void AddVrVolume(List<SkQuote> quotes, int i, ref double upSum, ref double dnSum)
        {
            double vol = (double)quotes[i].Volume;
            decimal chg = quotes[i].Close - quotes[i - 1].Close;
            if (chg > 0)
            {
                upSum += vol;
            }
            else if (chg < 0)
            {
                dnSum += vol;
            }
            else
            {
                upSum += vol / 2;
                dnSum += vol / 2;
            }
        }

        /// <summary>
        /// 把滑出窗口的第i根K线的分类成交量从滚动和剔除（与AddVrVolume对称）
        /// </summary>
        private static void RemoveVrVolume(List<SkQuote> quotes, int i, ref double upSum, ref double dnSum)
        {
            double vol = (double)quotes[i].Volume;
            decimal chg = quotes[i].Close - quotes[i - 1].Close;
            if (chg > 0)
            {
                upSum -= vol;
            }
            else if (chg < 0)
            {
                dnSum -= vol;
            }
            else
            {
                upSum -= vol / 2;
                dnSum -= vol / 2;
            }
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
