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
    public class KDJ_SMA : StgBase
    {
        public KDJ_SMA()
        {
        }

        public KDJ_SMA(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();
            sd.ArgDic["lookbackPeriods"] = 14;
            sd.ArgDic["signalPeriods"] = 3;
            sd.ArgDic["smoothPeriods"] = 3;
            sd.ArgDic["overUp"] = 80;
            sd.ArgDic["overDown"] = 20;
            sd.ArgDic["smaShortPeriods"] = 10;
            sd.ArgDic["smaLongPeriods"] = 20;

            sd.ArgDic["mode"] = 0;
            sd.ArgDic["sendMode"] = 0;
            sd.ArgDic["stopLoss"] = 5.0m;

            //手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
			sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };


            sd.ArgDescDic["lookbackPeriods"] = new ArgDesc() { Text = "KDJ周期", Explain = "KDJ指标计算周期", Type = "number" };


            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };


            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };


            sd.ArgDescDic["overDown"] = new ArgDesc() { Text = "超卖线", Explain = "超卖区域阈值", Type = "number" };


            sd.ArgDescDic["overUp"] = new ArgDesc() { Text = "超买线", Explain = "超买区域阈值", Type = "number" };


            sd.ArgDescDic["signalPeriods"] = new ArgDesc() { Text = "信号线周期", Explain = "D线平滑周期", Type = "number" };


            sd.ArgDescDic["smaLongPeriods"] = new ArgDesc() { Text = "长均线周期", Explain = "SMA长周期", Type = "number" };


            sd.ArgDescDic["smaShortPeriods"] = new ArgDesc() { Text = "短均线周期", Explain = "SMA短周期", Type = "number" };


            sd.ArgDescDic["smoothPeriods"] = new ArgDesc() { Text = "平滑周期", Explain = "K线平滑周期", Type = "number" };
            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;
            sd.MidValDic["kdj"] = 50;
            sd.ColorDic["kdj-K"] = "#F6465D";
            sd.ColorDic["kdj-D"] = "#E0A166";
            sd.ColorDic["kdj-J"] = "#C562A6";
            return sd;
        }

        private class State
        {
            public int Status { get; set; }

            public decimal Num { get; set; }

            public decimal LastOpenPrice { get; set; }
        }

        private Dictionary<string, State> _stateDic = new Dictionary<string, State>();

        public override void OnSendOrder(TableUnit tu, decimal price)
        {
            base.OnSendOrder(tu, price);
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
            s.LastOpenPrice = price;
        }

        public override void OnBar(Period period, TableUnit tu, bool isFinal, SkQuote tq)
        {
            base.OnBar(period, tu, isFinal, tq);
            if (!isFinal) return;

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

            {
                if (tu.QuoteList.Count > 15)
                {
                    int mode = Convert.ToInt32(ArgDic["mode"]);
                    int sendMode = Convert.ToInt32(ArgDic["sendMode"]);

                    var overUp=Convert.ToInt32(ArgDic["overUp"]);
                    var overDown=Convert.ToInt32(ArgDic["overDown"]);

                    var q = tu.QuoteList.Last();

                    var smaShort=tu.QuoteList.GetSma(Convert.ToInt32(ArgDic["smaShortPeriods"])).ToList();
                    var smaLong = tu.QuoteList.GetSma(Convert.ToInt32(ArgDic["smaLongPeriods"])).ToList() ;

                    var smaShort1 = smaShort[smaShort.Count - 1];
                    var smaLong1 = smaLong[smaLong.Count - 1];

                    var kdj = tu.QuoteList.GetStoch(Convert.ToInt32(ArgDic["lookbackPeriods"]), Convert.ToInt32(ArgDic["signalPeriods"]), Convert.ToInt32(ArgDic["smoothPeriods"])).ToList();

                    var kdj1 = kdj[kdj.Count - 1];
                    var kdj2 = kdj[kdj.Count - 2];
                    var kdj3 = kdj[kdj.Count - 3];

                    Plot("kdj", "K", PlotType.LINE, kdj1.K);
                    Plot("kdj", "D", PlotType.LINE, kdj1.D);
                    Plot("kdj", "J", PlotType.LINE, kdj1.J);

                    var num = Convert.ToDecimal(ArgDic["lots"]);
                    var lotsMode = Convert.ToInt32(ArgDic["lotsMode"]);
                    if (lotsMode == 1)
                    {
                        var sym = GetSymbol(tu.MktSymbol);
                        num = (Convert.ToDecimal(ArgDic["money"]) / (q.Close * sym.multiplier * sym.margin_ratio));
                        if (sym.symbol_type == (int)SymbolType.COIN)
                        {
                            if (sym.scale <= 0) num = 0;
                            num = (int)(num * sym.scale) / (decimal)sym.scale;
                        }
                        else
                        {
                            num = (int)num;
                        }
                    }


                    if (s.Status == 0)
                    {
                        if (smaShort1.Sma>smaLong1.Sma&& kdj1.K < overDown && kdj1.D < overDown && kdj2.K < kdj2.D && kdj1.K > kdj1.D  && mode != 2 && num > 0) // 买不起一手(num<=0)时不建仓
                        {
                            s.Status = 1;
                            s.Num = num;
                            Trade(tu.MktSymbol, OrderType.BUY, q.Close, num, period, sendMode);
                        }
                        if (smaShort1.Sma < smaLong1.Sma && kdj1.K > overUp && kdj1.D > overUp && kdj2.K > kdj2.D && kdj1.K<kdj1.D && mode != 1 && num > 0) // 买不起一手(num<=0)时不建仓
                        {
                            s.Status = 2;
                            s.Num = num;
                            Trade(tu.MktSymbol, OrderType.SELL, q.Close, num, period, sendMode);
                        }
                    }
                    else if (s.Status == 1)
                    {
                        // 止损检查
                        var _sl = Convert.ToDecimal(ArgDic["stopLoss"]);
                        if (_sl > 0 && s.LastOpenPrice > 0 && q.Close < s.LastOpenPrice * (1 - _sl / 100m))
                        {
                            Trade(tu.MktSymbol, OrderType.SELL_TO_COVER, q.Close, s.Num, period, sendMode);
                            s.Status = 0; s.Num = 0; s.LastOpenPrice = 0;
                            return;
                        }

                        // 均线死叉 + KDJ高位死叉：先平多（仅做多模式下不开空，但卖出信号照样要平多）
                        if (smaShort1.Sma < smaLong1.Sma && kdj1.K > overUp && kdj1.D > overUp && kdj2.K > kdj2.D && kdj1.K < kdj1.D)
                        {
                            var oriNum = s.Num;
                            s.Num = 0;
                            Trade(tu.MktSymbol, OrderType.SELL_TO_COVER, q.Close, oriNum, period, sendMode);
                            s.Status = 0;

                            // 反手开空（双向和仅做空模式；买不起一手(num<=0)时不反手开仓，保持空仓）
                            if (mode != 1 && num > 0)
                            {
                                s.Status = 2;
                                s.Num = num;
                                Trade(tu.MktSymbol, OrderType.SELL, q.Close, num, period, sendMode);
                            }
                        }
                    }
                    else if (s.Status == 2)
                    {
                        // 止损检查
                        var _sl2 = Convert.ToDecimal(ArgDic["stopLoss"]);
                        if (_sl2 > 0 && s.LastOpenPrice > 0 && q.Close > s.LastOpenPrice * (1 + _sl2 / 100m))
                        {
                            Trade(tu.MktSymbol, OrderType.BUY_TO_COVER, q.Close, s.Num, period, sendMode);
                            s.Status = 0; s.Num = 0; s.LastOpenPrice = 0;
                            return;
                        }

                        // 均线金叉 + KDJ低位金叉：先平空（仅做空模式下不开多，但买入信号照样要平空）
                        if (smaShort1.Sma > smaLong1.Sma && kdj1.K < overDown && kdj1.D < overDown && kdj2.K < kdj2.D && kdj1.K > kdj1.D)
                        {
                            var oriNum = s.Num;
                            s.Num = 0;
                            Trade(tu.MktSymbol, OrderType.BUY_TO_COVER, q.Close, oriNum, period, sendMode);
                            s.Status = 0;

                            // 反手开多（双向和仅做多模式；买不起一手(num<=0)时不反手开仓，保持空仓）
                            if (mode != 2 && num > 0)
                            {
                                s.Status = 1;
                                s.Num = num;
                                Trade(tu.MktSymbol, OrderType.BUY, q.Close, num, period, sendMode);
                            }
                        }
                    }
                }
            }
        }
    }
}
