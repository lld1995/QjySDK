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
    /// 标准BBI交易策略（多空分界线）
    /// 策略逻辑：
    /// - 模式0：收盘价上穿BBI做多，收盘价下穿BBI做空
    /// - 模式1：价格穿越BBI且BBI同向（做多要求BBI向上，做空要求BBI向下）
    /// 指标口径：通达信标准BBI
    ///          BBI = (MA(收盘价, period1) + MA(收盘价, period2) + MA(收盘价, period3) + MA(收盘价, period4)) / 4
    /// </summary>
    public class BBI : StgBase
    {
        public BBI()
        {
        }

        public BBI(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // BBI参数
            sd.ArgDic["period1"] = 3;               // 均线1周期
            sd.ArgDic["period2"] = 6;               // 均线2周期
            sd.ArgDic["period3"] = 12;              // 均线3周期
            sd.ArgDic["period4"] = 24;              // 均线4周期
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period1"] = new ArgDesc() { Text = "均线1周期", Explain = "BBI的第1条均线周期，默认3", Type = "number" };
            sd.ArgDescDic["period2"] = new ArgDesc() { Text = "均线2周期", Explain = "BBI的第2条均线周期，默认6", Type = "number" };
            sd.ArgDescDic["period3"] = new ArgDesc() { Text = "均线3周期", Explain = "BBI的第3条均线周期，默认12", Type = "number" };
            sd.ArgDescDic["period4"] = new ArgDesc() { Text = "均线4周期", Explain = "BBI的第4条均线周期，默认24", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:价格穿越BBI|1:价格穿越BBI且BBI同向", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 0;

            // BBI颜色配置
            sd.ColorDic["main-BBI"] = "#2196F3";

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

            int period1 = Convert.ToInt32(ArgDic["period1"]);
            int period2 = Convert.ToInt32(ArgDic["period2"]);
            int period3 = Convert.ToInt32(ArgDic["period3"]);
            int period4 = Convert.ToInt32(ArgDic["period4"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);

            var q = tu.QuoteList.Last();

            // 计算BBI指标：四条均线均就绪时求平均；取最近两根及最近两根收盘价
            double? bbi1 = null;
            double? bbi2 = null;
            double close1 = (double)q.Close;
            double close2 = close1;
            if (tu.QuoteList.Count >= 2)
            {
                close2 = (double)tu.QuoteList[tu.QuoteList.Count - 2].Close;
            }

            if (period1 > 0 && period2 > 0 && period3 > 0 && period4 > 0)
            {
                var sma1List = tu.QuoteList.GetSma(period1).ToList();
                var sma2List = tu.QuoteList.GetSma(period2).ToList();
                var sma3List = tu.QuoteList.GetSma(period3).ToList();
                var sma4List = tu.QuoteList.GetSma(period4).ToList();
                int count = Math.Min(Math.Min(sma1List.Count, sma2List.Count), Math.Min(sma3List.Count, sma4List.Count));
                var bbiList = new List<double?>();
                for (int i = 0; i < count; i++)
                {
                    var v1 = sma1List[i].Sma;
                    var v2 = sma2List[i].Sma;
                    var v3 = sma3List[i].Sma;
                    var v4 = sma4List[i].Sma;
                    bbiList.Add(v1.HasValue && v2.HasValue && v3.HasValue && v4.HasValue
                        ? (v1.Value + v2.Value + v3.Value + v4.Value) / 4d
                        : (double?)null);
                }

                int last = bbiList.Count - 1;
                if (last >= 1)
                {
                    bbi1 = bbiList[last];
                    bbi2 = bbiList[last - 1];
                }
            }

            // 绘制BBI指标（主图）
            if (bbi1.HasValue) Plot("main", "BBI", PlotType.LINE, bbi1);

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

            if (bbi1.HasValue && bbi2.HasValue)
            {
                double b1 = bbi1.Value;
                double b2 = bbi2.Value;

                if (signalMode == 1)
                {
                    // 模式1：价格上穿BBI且BBI向上做多，价格下穿BBI且BBI向下做空
                    buySignal = close2 <= b2 && close1 > b1 && b1 > b2;
                    sellSignal = close2 >= b2 && close1 < b1 && b1 < b2;
                    exitLong = sellSignal;
                    exitShort = buySignal;
                }
                else
                {
                    // 模式0：收盘价上穿BBI做多，收盘价下穿BBI做空
                    buySignal = close2 <= b2 && close1 > b1;
                    sellSignal = close2 >= b2 && close1 < b1;
                    exitLong = sellSignal;
                    exitShort = buySignal;
                }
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
