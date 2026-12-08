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
    /// 标准ROC交易策略（变动率指标 Rate of Change）
    /// 策略逻辑：
    /// - 模式0(零轴穿越)：ROC上穿0轴做多；ROC下穿0轴做空
    /// - 模式1(均线交叉)：ROC上穿其均线做多；ROC下穿其均线做空
    /// 指标口径：Skender.Stock.Indicators 的 GetRoc（百分比口径）：
    ///          ROC = (收盘价 / N周期前收盘价 - 1) * 100
    ///          MAROC = ROC的signalPeriod日简单平均（窗口内任一为null则null）
    /// </summary>
    public class ROC : StgBase
    {
        public ROC()
        {
        }

        public ROC(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // ROC参数
            sd.ArgDic["period"] = 12;               // ROC计算周期
            sd.ArgDic["signalPeriod"] = 6;          // ROC均线周期
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period"] = new ArgDesc() { Text = "ROC周期", Explain = "变动率回看的周期，通常为12", Type = "number" };
            sd.ArgDescDic["signalPeriod"] = new ArgDesc() { Text = "均线周期", Explain = "ROC均线的周期，通常为6", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:零轴穿越|1:ROC与其均线交叉", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // ROC颜色配置
            sd.ColorDic["sub0-ROC"] = "#2196F3";
            sd.ColorDic["sub0-MAROC"] = "#F0B90B";
            sd.ColorDic["sub0-Zero"] = "#9E9E9E";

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

            int periodN = Convert.ToInt32(ArgDic["period"]);
            int signalPeriod = Convert.ToInt32(ArgDic["signalPeriod"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);

            var q = tu.QuoteList.Last();

            // 计算ROC指标：当前K线和上一根K线的ROC、MAROC，数据不足(预热期)时为null
            double? roc1 = null;
            double? roc2 = null;
            double? ma1 = null;
            double? ma2 = null;
            if (periodN > 0)
            {
                var rocList = tu.QuoteList.GetRoc(periodN).ToList();
                int last = rocList.Count - 1;
                if (last >= 1)
                {
                    roc1 = rocList[last].Roc;
                    roc2 = rocList[last - 1].Roc;

                    // MAROC = ROC的signalPeriod日简单平均（窗口内任一为null则null）
                    var values = rocList.Select(x => x.Roc).ToList();
                    ma1 = CalcSma(values, last, signalPeriod);
                    ma2 = CalcSma(values, last - 1, signalPeriod);
                }
            }

            // 绘制ROC指标
            if (roc1.HasValue) Plot("sub0", "ROC", PlotType.LINE, roc1);
            if (ma1.HasValue) Plot("sub0", "MAROC", PlotType.LINE, ma1);
            Plot("sub0", "Zero", PlotType.XLINE, 0);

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
                // 模式1：ROC与其均线交叉：ROC上穿MAROC做多，ROC下穿MAROC做空
                buySignal = CrossesAbove(roc1, roc2, ma1, ma2);
                sellSignal = CrossesBelow(roc1, roc2, ma1, ma2);
                exitLong = sellSignal;
                exitShort = buySignal;
            }
            else
            {
                // 模式0：零轴穿越：ROC上穿0轴做多，ROC下穿0轴做空
                buySignal = CrossesAbove(roc1, roc2, 0, 0);
                sellSignal = CrossesBelow(roc1, roc2, 0, 0);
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
        /// 计算values中endIndex(含)往前window根的简单平均；window<=0、数量不足或窗口内任一值为null(预热期)时返回null
        /// </summary>
        private static double? CalcSma(List<double?> values, int endIndex, int window)
        {
            if (window <= 0 || endIndex < window - 1) return null;
            double sum = 0;
            for (int i = endIndex - window + 1; i <= endIndex; i++)
            {
                if (!values[i].HasValue) return null;
                sum += values[i].Value;
            }
            return sum / window;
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
