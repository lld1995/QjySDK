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
    /// 标准EMV交易策略（简易波动指标）
    /// 策略逻辑：
    /// - 交叉模式：EMV上穿其均线(MAEMV)做多、下穿其均线做空
    /// - 零轴模式：EMV上穿0做多、下穿0做空
    /// 指标口径（通达信）：MID = (最高价+最低价)/2
    ///          EMV = (MID-前一日MID) × (最高价-最低价) / 成交量，成交量为0的K线EMV记0
    ///          MAEMV = EMV的N日简单平均（见 CalcEmv）
    /// </summary>
    public class EMV : StgBase
    {
        public EMV()
        {
        }

        public EMV(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // EMV参数
            sd.ArgDic["maPeriod"] = 14;             // EMV均线周期
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["maPeriod"] = new ArgDesc() { Text = "EMV均线周期", Explain = "EMV均线的周期，通常为14", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:EMV与其均线交叉|1:零轴穿越", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // EMV颜色配置
            sd.ColorDic["sub0-EMV"] = "#2196F3";
            sd.ColorDic["sub0-MAEMV"] = "#F0B90B";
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

            int maPeriodN = Convert.ToInt32(ArgDic["maPeriod"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);

            var q = tu.QuoteList.Last();

            // 计算EMV指标：当前K线和上一根K线的值，数据不足(预热期)时为null
            double? emv1 = null;
            double? emv2 = null;
            double? maemv1 = null;
            double? maemv2 = null;
            if (maPeriodN > 0)
            {
                CalcEmv(tu.QuoteList, maPeriodN, out emv2, out emv1, out maemv2, out maemv1);
            }

            // 绘制EMV指标
            if (emv1.HasValue) Plot("sub0", "EMV", PlotType.LINE, emv1);
            if (maemv1.HasValue) Plot("sub0", "MAEMV", PlotType.LINE, maemv1);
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
                // 模式1：零轴穿越，EMV上穿0做多、下穿0做空
                buySignal = CrossesAbove(emv2, emv1, 0d, 0d);
                sellSignal = CrossesBelow(emv2, emv1, 0d, 0d);
                exitLong = sellSignal;
                exitShort = buySignal;
            }
            else
            {
                // 模式0：EMV与其均线交叉，EMV上穿MAEMV做多、下穿MAEMV做空
                buySignal = CrossesAbove(emv2, emv1, maemv2, maemv1);
                sellSignal = CrossesBelow(emv2, emv1, maemv2, maemv1);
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
        /// 标准EMV（通达信口径）：
        ///   MID = (最高价+最低价)/2
        ///   EMV = (MID-前一日MID) × (最高价-最低价) / 成交量；成交量为0的K线EMV记0（避免除零）
        ///   MAEMV = 最近N根EMV的简单平均
        /// EMV从下标1开始有值（需要前一日MID），MAEMV需满N根EMV，数据不足时为null。
        /// 输出最近两根的EMV、MAEMV值。
        /// </summary>
        private static void CalcEmv(List<SkQuote> quotes, int n,
            out double? emvPrev, out double? emvLast, out double? maPrev, out double? maLast)
        {
            emvPrev = null;
            emvLast = null;
            maPrev = null;
            maLast = null;
            if (n <= 0 || quotes.Count < 2) return;

            double? emv = null;
            double maSum = 0;
            var maWindow = new Queue<double>();

            // 从下标1开始逐根计算（EMV需要前一日中价）
            for (int i = 1; i < quotes.Count; i++)
            {
                double mid = (double)(quotes[i].High + quotes[i].Low) / 2d;
                double prevMid = (double)(quotes[i - 1].High + quotes[i - 1].Low) / 2d;
                double range = (double)(quotes[i].High - quotes[i].Low);
                double vol = (double)quotes[i].Volume;

                // 成交量为0的K线EMV记0，避免除零
                double cur = vol > 0 ? (mid - prevMid) * range / vol : 0d;

                emvPrev = emv;
                emv = cur;

                // MAEMV：最近N根EMV的滚动简单平均，不足N根时为null
                maPrev = maLast;
                maSum += cur;
                maWindow.Enqueue(cur);
                if (maWindow.Count > n)
                {
                    maSum -= maWindow.Dequeue();
                }
                maLast = maWindow.Count >= n ? maSum / n : (double?)null;
            }

            emvLast = emv;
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
