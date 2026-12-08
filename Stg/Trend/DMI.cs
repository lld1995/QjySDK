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
    /// 标准DMI交易策略（动向指标）
    /// 策略逻辑：
    /// - 模式0：PDI上穿MDI（金叉）做多、PDI下穿MDI（死叉）做空
    /// - 模式1：DI交叉且ADX高于阈值并较上一根上升（趋势走强）才开仓
    /// - 出场：与开仓信号相反（死叉平多、金叉平空），出场不做ADX过滤
    /// 指标口径：Skender.Stock.Indicators 的 GetAdx，+DI(PDI)上升动向线、-DI(MDI)下降动向线、
    ///          ADX平均动向指数均为 Wilder 平滑，指标口径与通达信 DMI 一致
    /// </summary>
    public class DMI : StgBase
    {
        public DMI()
        {
        }

        public DMI(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // DMI参数
            sd.ArgDic["period"] = 14;               // DMI计算周期
            sd.ArgDic["adxThreshold"] = 20;         // ADX阈值
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period"] = new ArgDesc() { Text = "DMI周期", Explain = "PDI、MDI、ADX的计算周期，通常为14", Type = "number" };
            sd.ArgDescDic["adxThreshold"] = new ArgDesc() { Text = "ADX阈值", Explain = "信号模式1下ADX必须高于该值且较上一根上升才开仓", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:PDI与MDI交叉|1:DI交叉且ADX走强", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // DMI颜色配置
            sd.ColorDic["sub0-PDI"] = "#0ECB81";
            sd.ColorDic["sub0-MDI"] = "#F6465D";
            sd.ColorDic["sub0-ADX"] = "#F0B90B";
            sd.ColorDic["sub0-Threshold"] = "#9E9E9E";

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
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);
            double adxThreshold = Convert.ToDouble(ArgDic["adxThreshold"]);

            var q = tu.QuoteList.Last();

            // 计算DMI指标：当前K线和上一根K线的PDI、MDI、ADX，数据不足(预热期)时为null
            double? pdi1 = null;
            double? pdi2 = null;
            double? mdi1 = null;
            double? mdi2 = null;
            double? adx1 = null;
            double? adx2 = null;
            if (periodN > 0)
            {
                var adxList = tu.QuoteList.GetAdx(periodN).ToList();
                int last = adxList.Count - 1;
                if (last >= 1)
                {
                    pdi1 = adxList[last].Pdi;
                    pdi2 = adxList[last - 1].Pdi;
                    mdi1 = adxList[last].Mdi;
                    mdi2 = adxList[last - 1].Mdi;
                    adx1 = adxList[last].Adx;
                    adx2 = adxList[last - 1].Adx;
                }
            }

            // 绘制DMI指标
            if (pdi1.HasValue) Plot("sub0", "PDI", PlotType.LINE, pdi1);
            if (mdi1.HasValue) Plot("sub0", "MDI", PlotType.LINE, mdi1);
            if (adx1.HasValue) Plot("sub0", "ADX", PlotType.LINE, adx1);
            Plot("sub0", "Threshold", PlotType.XLINE, adxThreshold);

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

            if (pdi1.HasValue && pdi2.HasValue && mdi1.HasValue && mdi2.HasValue)
            {
                double p1 = pdi1.Value;
                double p2 = pdi2.Value;
                double m1 = mdi1.Value;
                double m2 = mdi2.Value;

                // PDI上穿MDI为金叉，PDI下穿MDI为死叉
                bool rawGolden = p2 <= m2 && p1 > m1;
                bool rawDeath = p2 >= m2 && p1 < m1;

                if (signalMode == 1)
                {
                    // 模式1：DI交叉且ADX高于阈值并较上一根上升（趋势走强）才开仓
                    bool adxStrong = adx1.HasValue && adx2.HasValue
                        && adx1.Value > adxThreshold && adx1.Value > adx2.Value;
                    buySignal = rawGolden && adxStrong;
                    sellSignal = rawDeath && adxStrong;
                }
                else
                {
                    // 模式0：PDI与MDI交叉即触发信号
                    buySignal = rawGolden;
                    sellSignal = rawDeath;
                }

                // 出场：与开仓信号相反（出场不需要ADX过滤）
                exitLong = rawDeath;
                exitShort = rawGolden;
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
