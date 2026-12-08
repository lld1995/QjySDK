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
    /// 标准OBV交易策略（能量潮）
    /// 策略逻辑：
    /// - 交叉模式：OBV上穿其均线做多、下穿其均线做空
    /// - 突破模式：OBV突破N周期新高做多、跌破N周期新低做空
    /// 指标口径：Skender.Stock.Indicators 的 GetObv
    ///          OBV：收盘价高于前收加成交量、低于前收减成交量、平盘不变，逐根累计
    ///          OBVMA 为 OBV 的简单移动平均（库内 ObvSma）
    /// </summary>
    public class OBV : StgBase
    {
        public OBV()
        {
        }

        public OBV(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // OBV参数
            sd.ArgDic["maPeriod"] = 30;             // OBV均线周期
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["maPeriod"] = new ArgDesc() { Text = "均线周期", Explain = "OBV均线的计算周期，通常为30", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:OBV与其均线交叉|1:OBV突破N日新高新低", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // OBV颜色配置
            sd.ColorDic["sub0-OBV"] = "#2196F3";
            sd.ColorDic["sub0-OBVMA"] = "#F0B90B";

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
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);

            var q = tu.QuoteList.Last();

            // 计算OBV指标：当前K线和上一根K线的值；maPeriod<=0时不调用库(视为未就绪)
            double? obv1 = null;
            double? obv2 = null;
            double? obvMa1 = null;
            double? obvMa2 = null;
            List<ObvResult> obvList = null;
            if (maPeriod > 0)
            {
                obvList = tu.QuoteList.GetObv(maPeriod).ToList();
                int last = obvList.Count - 1;
                if (last >= 1)
                {
                    obv1 = obvList[last].Obv;
                    obv2 = obvList[last - 1].Obv;
                    obvMa1 = obvList[last].ObvSma;
                    obvMa2 = obvList[last - 1].ObvSma;
                }
            }

            // 绘制OBV指标
            if (obv1.HasValue) Plot("sub0", "OBV", PlotType.LINE, obv1);
            if (obvMa1.HasValue) Plot("sub0", "OBVMA", PlotType.LINE, obvMa1);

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
                // 突破模式：OBV突破N周期新高做多、跌破N周期新低做空（窗口不含当前K线）
                if (obvList != null && obvList.Count >= maPeriod + 2)
                {
                    int cnt = obvList.Count;
                    double v1 = obvList[cnt - 1].Obv;
                    double v2 = obvList[cnt - 2].Obv;

                    // 上一根之前maPeriod根OBV的最大/最小值
                    double prevMax = double.MinValue;
                    double prevMin = double.MaxValue;
                    for (int i = cnt - 2 - maPeriod; i <= cnt - 3; i++)
                    {
                        double v = obvList[i].Obv;
                        if (v > prevMax) prevMax = v;
                        if (v < prevMin) prevMin = v;
                    }

                    // 当前之前maPeriod根OBV的最大/最小值
                    double curMax = double.MinValue;
                    double curMin = double.MaxValue;
                    for (int i = cnt - 1 - maPeriod; i <= cnt - 2; i++)
                    {
                        double v = obvList[i].Obv;
                        if (v > curMax) curMax = v;
                        if (v < curMin) curMin = v;
                    }

                    buySignal = v2 <= prevMax && v1 > curMax;
                    sellSignal = v2 >= prevMin && v1 < curMin;
                    exitLong = sellSignal;
                    exitShort = buySignal;
                }
            }
            else
            {
                // 交叉模式：OBV上穿其均线做多，下穿其均线做空
                buySignal = CrossesAbove(obv2, obvMa2, obv1, obvMa1);
                sellSignal = CrossesBelow(obv2, obvMa2, obv1, obvMa1);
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
