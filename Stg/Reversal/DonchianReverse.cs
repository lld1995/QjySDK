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
    public class DonchianReverse : StgBase
    {
        public DonchianReverse()
        {
        }

        public DonchianReverse(string id) : base(id)
        {
        }

		public override StgDesc GetStgDesc()
        {
            var sd=new StgDesc();
            sd.ArgDic["lookbackPeriods"] = 20;
            sd.ArgDic["lossRate"] = 0.03m;
            sd.ArgDic["mode"] = 0;
            sd.ArgDic["sendMode"] = 0;

            sd.ArgDic["highBound"] = 0;
            sd.ArgDic["lowBound"] = 0;

			//手数控制
			sd.ArgDic["lotsMode"] = 1;
			sd.ArgDic["lots"] = 1.0m;
			sd.ArgDic["money"] = 10000m;

			sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" }; 
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
			sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };


			sd.ArgDescDic["highBound"] = new ArgDesc() { Text = "上边界", Explain = "通道上边界偏移", Type = "number" };


			sd.ArgDescDic["lookbackPeriods"] = new ArgDesc() { Text = "回溯周期", Explain = "唐奇安通道计算周期", Type = "number" };


			sd.ArgDescDic["lossRate"] = new ArgDesc() { Text = "止损比例", Explain = "止损触发的价格百分比", Type = "number" };


			sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };


			sd.ArgDescDic["lowBound"] = new ArgDesc() { Text = "下边界", Explain = "通道下边界偏移", Type = "number" };


			sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

			sd.MaxSymbolNum = 1000;
			sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;
            sd.ColorDic["main-up"] = "#FF5722";
            sd.ColorDic["main-low"] = "#2196F3";
			return sd;
        }

        private class State
        {
            public int Status { get;set; }

            public decimal LossPrice { get; set; }

            public decimal Num { get; set; }
        }

        private Dictionary<string, State> _stateDic = new Dictionary<string, State>();

		public override void OnBar(Period period, TableUnit tu, bool isFinal,SkQuote tq)
        {
            base.OnBar(period, tu, isFinal, tq);
            if (!isFinal) return;
			{
				if (tu.QuoteList.Count > 1)
				{
					int mode = Convert.ToInt32(ArgDic["mode"]);
					int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
                    var q = tu.QuoteList.Last();
					var dca = tu.QuoteList.GetDonchian(Convert.ToInt32(ArgDic["lookbackPeriods"])).ToList();

					var dca1 = dca[dca.Count - 1];
					Plot("main", "up", PlotType.LINE, (double?)dca1.UpperBand);
					Plot("main", "low", PlotType.LINE, (double?)dca1.LowerBand);

                    var dca2 = dca[dca.Count - 2];
					// 通道需要 lookbackPeriods 根K线才有值，预热期直接跳过
					if (!dca2.UpperBand.HasValue || !dca2.LowerBand.HasValue || !dca2.Centerline.HasValue) return;
					var num = Convert.ToDecimal(ArgDic["lots"]);
					var lotsMode = Convert.ToInt32(ArgDic["lotsMode"]);
					if (lotsMode == 1)
					{
						var sym = GetSymbol(tu.MktSymbol);
						num = (Convert.ToDecimal(ArgDic["money"]) / (q.Close * sym.multiplier * sym.margin_ratio));
						if (sym.symbol_type == (int)SymbolType.COIN)
						{
							// scale 非法时按 0 手处理，不能 return（会跳过后面的出场逻辑）
							num = sym.scale <= 0 ? 0 : (int)(num * sym.scale) / (decimal)sym.scale;
						}
						else
						{
							num = (int)num;
						}
					}

					State s = null;
                    var sk = tu.GetStateKey();
                    if (_stateDic.ContainsKey(sk))
                    {
                        s = _stateDic[sk];
                    }
                    else
                    {
                        s=new State();
                        _stateDic[sk] = s;
                    }

					if (s.Status == 0)
					{
						// 买不起一手(num<=0)时不建仓
						if (q.Close > dca2.UpperBand && mode!=1 && num > 0)
						{
                            s.Num = num;
                            s.Status = 2;
                            s.LossPrice = q.Close * (1 + Convert.ToDecimal(ArgDic["lossRate"]));
                            Trade(tu.MktSymbol, OrderType.SELL, q.Close, num, period, sendMode);
                        }
						if (q.Close < dca2.LowerBand && mode != 2 && num > 0)
						{
                            s.Num = num;
                            s.Status = 1;
                            s.LossPrice = q.Close * (1 - Convert.ToDecimal(ArgDic["lossRate"]));
                            Trade(tu.MktSymbol, OrderType.BUY, q.Close, num, period, sendMode);
                        }
					}
					else if (s.Status == 1)
					{
                        if (s.Num > 0)
                        {
                            int close = 0;
                            if (q.Close < s.LossPrice)
                            {
                                close = 1;
                            }
                            if (q.Close > dca2.UpperBand)
                            {
                                close = 2;
                            }
                            if (close > 0)
                            {
								var oriNum = s.Num;
								s.Num =0;
                                Trade(tu.MktSymbol, OrderType.SELL_TO_COVER, q.Close, oriNum, period, sendMode);
                            }
                            if (close > 1)
                            {
                                if (mode != 1 && num > 0)
                                {
                                    s.Num = num;
                                    s.Status = 2;
									s.LossPrice = q.Close * (1 + Convert.ToDecimal(ArgDic["lossRate"]));
                                    Trade(tu.MktSymbol, OrderType.SELL, q.Close, num, period, sendMode);
                                }
                                else
                                {
                                    s.Status = 0;
                                }
                            }
                        }
                        else
                        {
                            if (q.Close > dca2.Centerline)
                            {
                                s.Status = 0;
                            }
                        }
                    }
					else if (s.Status == 2)
					{
                        if (s.Num > 0)
                        {
                            int close = 0;
                            if (q.Close > s.LossPrice)
                            {
                                close = 1;
                            }
                            if (q.Close < dca2.LowerBand)
                            {
                                close = 2;
                            }
                            if (close > 0)
                            {
								var oriNum = s.Num;
								s.Num = 0;
                                Trade(tu.MktSymbol, OrderType.BUY_TO_COVER, q.Close, oriNum, period, sendMode);
                            }
                            if (close > 1)
                            {
                                if (mode != 2 && num > 0)
                                {
                                    s.Num = num;
                                    s.Status = 1;
									s.LossPrice = q.Close * (1 - Convert.ToDecimal(ArgDic["lossRate"]));
                                    Trade(tu.MktSymbol, OrderType.BUY, q.Close, num, period, sendMode);
                                }
                                else
                                {
                                    s.Status = 0;
                                }
                            }
                        }
                        else
                        {
                            if (q.Close < dca2.Centerline)
                            {
                                s.Status = 0;
                            }
                        }
                    }
				}
			}
		}
    }
}
