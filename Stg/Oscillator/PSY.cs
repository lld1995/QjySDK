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
    /// 标准PSY交易策略（心理线）
    /// 策略逻辑：
    /// - 模式0（超买超卖反转）：PSY从下方突破超卖线做多（市场过度悲观后转强），PSY从上方跌破超买线做空（市场过度乐观后转弱）
    /// - 模式1：PSY上穿PSYMA做多，PSY下穿PSYMA做空
    /// 指标口径：通达信标准PSY（见 CalcPsy）
    ///          PSY = N日内上涨天数 / N * 100（上涨=收盘价高于前一日收盘价）
    ///          PSYMA = PSY的M日简单移动平均
    /// </summary>
    public class PSY : StgBase
    {
        public PSY()
        {
        }

        public PSY(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // PSY参数
            sd.ArgDic["period"] = 12;               // PSY计算周期
            sd.ArgDic["signalPeriod"] = 6;          // PSYMA周期
            sd.ArgDic["oversold"] = 25;             // 超卖线
            sd.ArgDic["overbought"] = 75;           // 超买线
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period"] = new ArgDesc() { Text = "PSY周期", Explain = "心理线统计上涨天数的周期，通常为12", Type = "number" };
            sd.ArgDescDic["signalPeriod"] = new ArgDesc() { Text = "信号周期", Explain = "PSY均线的周期，通常为6", Type = "number" };
            sd.ArgDescDic["oversold"] = new ArgDesc() { Text = "超卖线", Explain = "PSY从下方突破该值时做多", Type = "number" };
            sd.ArgDescDic["overbought"] = new ArgDesc() { Text = "超买线", Explain = "PSY从上方跌破该值时做空", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:超买超卖区反转|1:PSY与其均线交叉", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // PSY颜色配置
            sd.ColorDic["sub0-PSY"] = "#2196F3";
            sd.ColorDic["sub0-PSYMA"] = "#F0B90B";
            sd.ColorDic["sub0-Overbought"] = "#F6465D";
            sd.ColorDic["sub0-Oversold"] = "#0ECB81";

            // 中值线配置
            sd.MidValDic["sub0"] = 50;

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
            double overbought = Convert.ToDouble(ArgDic["overbought"]);
            double oversold = Convert.ToDouble(ArgDic["oversold"]);

            var q = tu.QuoteList.Last();

            // 计算PSY指标：当前K线和上一根K线的值，数据不足(预热期)时为null
            double? psy1 = null;
            double? psy2 = null;
            double? psyma1 = null;
            double? psyma2 = null;
            if (periodN > 0 && signalPeriod > 0)
            {
                CalcPsy(tu.QuoteList, periodN, signalPeriod, out psy2, out psyma2, out psy1, out psyma1);
            }

            // 绘制PSY指标
            if (psy1.HasValue) Plot("sub0", "PSY", PlotType.LINE, psy1);
            if (psyma1.HasValue) Plot("sub0", "PSYMA", PlotType.LINE, psyma1);
            Plot("sub0", "Overbought", PlotType.XLINE, overbought);
            Plot("sub0", "Oversold", PlotType.XLINE, oversold);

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

            if (psy1.HasValue && psy2.HasValue && psyma1.HasValue && psyma2.HasValue)
            {
                double p1 = psy1.Value;
                double p2 = psy2.Value;
                double avg1 = psyma1.Value;
                double avg2 = psyma2.Value;

                if (signalMode == 1)
                {
                    // 模式1：PSY上穿PSYMA做多，PSY下穿PSYMA做空
                    buySignal = p2 <= avg2 && p1 > avg1;
                    sellSignal = p2 >= avg2 && p1 < avg1;
                    exitLong = sellSignal;
                    exitShort = buySignal;
                }
                else
                {
                    // 模式0：PSY从下方突破超卖线做多，PSY从上方跌破超买线做空
                    buySignal = p2 <= oversold && p1 > oversold;
                    sellSignal = p2 >= overbought && p1 < overbought;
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
        /// 标准PSY（通达信口径）：
        ///   PSY = N日内上涨天数 / N * 100（上涨=收盘价高于前一日收盘价）
        ///   PSYMA = 最近M个PSY的简单移动平均
        /// 输出最近两根的PSY、PSYMA值，数据不足时为null。
        /// </summary>
        private static void CalcPsy(List<SkQuote> quotes, int n, int m,
            out double? psyPrev, out double? psymaPrev, out double? psy, out double? psyma)
        {
            psyPrev = null;
            psymaPrev = null;
            psy = null;
            psyma = null;
            if (n <= 0 || m <= 0 || quotes.Count < n + 1) return;

            var psyList = new List<double>();
            for (int i = n; i < quotes.Count; i++)
            {
                int upCount = 0;
                for (int j = i - n + 1; j <= i; j++)
                {
                    if (quotes[j].Close > quotes[j - 1].Close) upCount++;
                }

                // 分母n已保证>0，无除零风险
                psyList.Add(upCount / (double)n * 100d);
            }

            for (int i = m - 1; i < psyList.Count; i++)
            {
                double sum = 0;
                for (int j = i - m + 1; j <= i; j++)
                {
                    sum += psyList[j];
                }

                psyPrev = psy;
                psymaPrev = psyma;
                psy = psyList[i];
                // 分母m已保证>0，无除零风险
                psyma = sum / m;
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
