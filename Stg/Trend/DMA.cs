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
    /// 标准DMA交易策略（平行线差指标）
    /// 策略逻辑：
    /// - 模式0：DIF上穿DIFMA（金叉）做多，DIF下穿DIFMA（死叉）做空
    /// - 模式1：DIF上穿0轴做多，DIF下穿0轴做空
    /// 指标口径：通达信标准DMA
    ///          DIF = MA(收盘价, 短期周期) - MA(收盘价, 长期周期)
    ///          DIFMA = MA(DIF, 信号周期)
    /// </summary>
    public class DMA : StgBase
    {
        public DMA()
        {
        }

        public DMA(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // DMA参数
            sd.ArgDic["shortPeriod"] = 10;          // 短期均线周期
            sd.ArgDic["longPeriod"] = 50;           // 长期均线周期
            sd.ArgDic["signalPeriod"] = 10;         // DIFMA周期
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["shortPeriod"] = new ArgDesc() { Text = "短期周期", Explain = "短期均线的周期，通常为10", Type = "number" };
            sd.ArgDescDic["longPeriod"] = new ArgDesc() { Text = "长期周期", Explain = "长期均线的周期，通常为50", Type = "number" };
            sd.ArgDescDic["signalPeriod"] = new ArgDesc() { Text = "信号周期", Explain = "DIFMA（DIF的均线）的周期，通常为10", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:DIF与DIFMA交叉|1:DIF零轴穿越", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // DMA颜色配置
            sd.ColorDic["sub0-DIF"] = "#2196F3";
            sd.ColorDic["sub0-DIFMA"] = "#F0B90B";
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

            int shortPeriod = Convert.ToInt32(ArgDic["shortPeriod"]);
            int longPeriod = Convert.ToInt32(ArgDic["longPeriod"]);
            int signalPeriod = Convert.ToInt32(ArgDic["signalPeriod"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);

            var q = tu.QuoteList.Last();

            // 计算DMA指标：DIF = 短期均线 - 长期均线，DIFMA = DIF的signalPeriod日简单平均
            double? dif1 = null;
            double? dif2 = null;
            double? difma1 = null;
            double? difma2 = null;
            if (shortPeriod > 0 && longPeriod > 0 && signalPeriod > 0)
            {
                var smaShortList = tu.QuoteList.GetSma(shortPeriod).ToList();
                var smaLongList = tu.QuoteList.GetSma(longPeriod).ToList();
                int count = Math.Min(smaShortList.Count, smaLongList.Count);
                var difList = new List<double?>();
                for (int i = 0; i < count; i++)
                {
                    var maShort = smaShortList[i].Sma;
                    var maLong = smaLongList[i].Sma;
                    difList.Add(maShort.HasValue && maLong.HasValue ? maShort.Value - maLong.Value : (double?)null);
                }

                var difmaList = CalcDifma(difList, signalPeriod);
                int last = difList.Count - 1;
                if (last >= 1)
                {
                    dif1 = difList[last];
                    dif2 = difList[last - 1];
                    difma1 = difmaList[last];
                    difma2 = difmaList[last - 1];
                }
            }

            // 绘制DMA指标
            if (dif1.HasValue) Plot("sub0", "DIF", PlotType.LINE, dif1);
            if (difma1.HasValue) Plot("sub0", "DIFMA", PlotType.LINE, difma1);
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

            if (dif1.HasValue && dif2.HasValue && difma1.HasValue && difma2.HasValue)
            {
                double d1 = dif1.Value;
                double d2 = dif2.Value;
                double avg1 = difma1.Value;
                double avg2 = difma2.Value;

                if (signalMode == 1)
                {
                    // 模式1：DIF上穿0轴做多，DIF下穿0轴做空
                    buySignal = d2 <= 0 && d1 > 0;
                    sellSignal = d2 >= 0 && d1 < 0;
                    exitLong = sellSignal;
                    exitShort = buySignal;
                }
                else
                {
                    // 模式0：DIF上穿DIFMA做多，DIF下穿DIFMA做空
                    buySignal = d2 <= avg2 && d1 > avg1;
                    sellSignal = d2 >= avg2 && d1 < avg1;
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
        /// 对DIF序列做signalPeriod日简单移动平均得到DIFMA序列。
        /// 窗口内任一值为null时结果为null；signalPeriod<=0时全部为null（视为未就绪）。
        /// </summary>
        private static List<double?> CalcDifma(List<double?> difList, int signalPeriod)
        {
            var result = new List<double?>();
            for (int i = 0; i < difList.Count; i++)
            {
                if (signalPeriod <= 0 || i < signalPeriod - 1)
                {
                    result.Add(null);
                    continue;
                }

                double sum = 0;
                bool valid = true;
                for (int j = i - signalPeriod + 1; j <= i; j++)
                {
                    if (!difList[j].HasValue)
                    {
                        valid = false;
                        break;
                    }

                    sum += difList[j].Value;
                }

                // 分母signalPeriod已保证>0，无除零风险
                result.Add(valid ? sum / signalPeriod : (double?)null);
            }

            return result;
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
