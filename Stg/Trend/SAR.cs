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
    /// 标准SAR交易策略（抛物线转向）
    /// 策略逻辑：
    /// - SAR由价格上方转到价格下方（趋势由下降转上升）时做多
    /// - SAR由价格下方转到价格上方（趋势由上升转下降）时做空
    /// - 转向即反手：出场信号与反向开仓信号相同
    /// 指标口径：Skender.Stock.Indicators 的 GetParabolicSar，经典 Wilder 抛物线SAR：
    ///          上升趋势中SAR位于价格下方并逐级上移，下降趋势中SAR位于价格上方并逐级下移，
    ///          触及价格时反转；本策略以 SAR < 当根收盘价 视为上升趋势，反之为下降趋势
    /// </summary>
    public class SAR : StgBase
    {
        public SAR()
        {
        }

        public SAR(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // SAR参数
            sd.ArgDic["afStep"] = 0.02m;            // 加速因子步长
            sd.ArgDic["afMax"] = 0.2m;              // 加速因子上限
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["afStep"] = new ArgDesc() { Text = "加速因子步长", Explain = "SAR加速因子每步增加的值，通常为0.02", Type = "number" };
            sd.ArgDescDic["afMax"] = new ArgDesc() { Text = "加速因子上限", Explain = "SAR加速因子的最大值，通常为0.2", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 0;

            // SAR颜色配置
            sd.ColorDic["main-SAR"] = "#F0B90B";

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

            decimal afStep = Convert.ToDecimal(ArgDic["afStep"]);
            decimal afMax = Convert.ToDecimal(ArgDic["afMax"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);

            var q = tu.QuoteList.Last();

            // 计算SAR指标：当前K线的SAR值和最近两根K线的趋势方向，数据不足(预热期)时为null
            double? sar1 = null;
            bool? up1 = null;
            bool? up2 = null;
            if (afStep > 0 && afMax >= afStep)
            {
                var sarList = tu.QuoteList.GetParabolicSar((double)afStep, (double)afMax).ToList();
                int last = sarList.Count - 1;
                if (last >= 1)
                {
                    var r1 = sarList[last];
                    var r2 = sarList[last - 1];
                    if (r1.Sar.HasValue && r2.Sar.HasValue)
                    {
                        // SAR在当根收盘价下方为上升趋势，反之为下降趋势
                        sar1 = (double)r1.Sar.Value;
                        up1 = r1.Sar.Value < (double)tu.QuoteList[last].Close;
                        up2 = r2.Sar.Value < (double)tu.QuoteList[last - 1].Close;
                    }
                }
            }

            // 绘制SAR指标
            if (sar1.HasValue) Plot("main", "SAR", PlotType.LINE, sar1);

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

            if (up1.HasValue && up2.HasValue)
            {
                bool u1 = up1.Value;
                bool u2 = up2.Value;

                // SAR由下降转向上升做多，由上升转向下降做空（转向即反手）
                buySignal = !u2 && u1;
                sellSignal = u2 && !u1;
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
