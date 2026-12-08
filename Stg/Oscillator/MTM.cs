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
    /// 标准MTM交易策略（动量指标）
    /// 策略逻辑：
    /// - 模式0：MTM上穿MTMMA（动量转强）做多，MTM下穿MTMMA（动量转弱）做空
    /// - 模式1：MTM上穿0轴做多，MTM下穿0轴做空
    /// 指标口径：通达信标准MTM（见 CalcMtm）
    ///          MTM = 收盘价 - N日前的收盘价
    ///          MTMMA = MTM的M日简单移动平均
    /// </summary>
    public class MTM : StgBase
    {
        public MTM()
        {
        }

        public MTM(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // MTM参数
            sd.ArgDic["period"] = 12;               // MTM计算周期
            sd.ArgDic["signalPeriod"] = 6;          // MTMMA周期
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period"] = new ArgDesc() { Text = "MTM周期", Explain = "动量指标回看的周期，通常为12", Type = "number" };
            sd.ArgDescDic["signalPeriod"] = new ArgDesc() { Text = "信号周期", Explain = "MTM均线的周期，通常为6", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:MTM与其均线交叉|1:MTM零轴穿越", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // MTM颜色配置
            sd.ColorDic["sub0-MTM"] = "#2196F3";
            sd.ColorDic["sub0-MTMMA"] = "#F0B90B";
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

            // 计算MTM指标：当前K线和上一根K线的值，数据不足(预热期)时为null
            double? mtm1 = null;
            double? mtm2 = null;
            double? mtmma1 = null;
            double? mtmma2 = null;
            if (periodN > 0 && signalPeriod > 0)
            {
                CalcMtm(tu.QuoteList, periodN, signalPeriod, out mtm2, out mtmma2, out mtm1, out mtmma1);
            }

            // 绘制MTM指标
            if (mtm1.HasValue) Plot("sub0", "MTM", PlotType.LINE, mtm1);
            if (mtmma1.HasValue) Plot("sub0", "MTMMA", PlotType.LINE, mtmma1);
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

            if (mtm1.HasValue && mtm2.HasValue && mtmma1.HasValue && mtmma2.HasValue)
            {
                double v1 = mtm1.Value;
                double v2 = mtm2.Value;
                double avg1 = mtmma1.Value;
                double avg2 = mtmma2.Value;

                if (signalMode == 1)
                {
                    // 模式1：MTM上穿0轴做多，MTM下穿0轴做空
                    buySignal = v2 <= 0 && v1 > 0;
                    sellSignal = v2 >= 0 && v1 < 0;
                    exitLong = sellSignal;
                    exitShort = buySignal;
                }
                else
                {
                    // 模式0：MTM上穿MTMMA做多，MTM下穿MTMMA做空
                    buySignal = v2 <= avg2 && v1 > avg1;
                    sellSignal = v2 >= avg2 && v1 < avg1;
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
        /// 标准MTM（通达信口径）：
        ///   MTM = 收盘价 - N日前的收盘价
        ///   MTMMA = 最近M个MTM的简单移动平均
        /// 输出最近两根的MTM、MTMMA值，数据不足时为null。
        /// </summary>
        private static void CalcMtm(List<SkQuote> quotes, int n, int m,
            out double? mtmPrev, out double? mtmmaPrev, out double? mtm, out double? mtmma)
        {
            mtmPrev = null;
            mtmmaPrev = null;
            mtm = null;
            mtmma = null;
            if (n <= 0 || m <= 0 || quotes.Count < n + 1) return;

            var mtmList = new List<double>();
            for (int i = n; i < quotes.Count; i++)
            {
                mtmList.Add((double)(quotes[i].Close - quotes[i - n].Close));
            }

            for (int i = m - 1; i < mtmList.Count; i++)
            {
                double sum = 0;
                for (int j = i - m + 1; j <= i; j++)
                {
                    sum += mtmList[j];
                }

                mtmPrev = mtm;
                mtmmaPrev = mtmma;
                mtm = mtmList[i];
                // 分母m已保证>0，无除零风险
                mtmma = sum / m;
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
