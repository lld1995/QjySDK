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
    /// 标准CCI交易策略（顺势指标）
    /// 策略逻辑：
    /// - 顺势模式：CCI上穿+100做多、跌回+100以下平多；CCI下穿-100做空、回升到-100以上平空
    /// - 反转模式：CCI从-100下方回升上穿-100做多；从+100上方回落下穿+100做空
    /// 指标口径：Skender.Stock.Indicators 的 GetCci，与通达信 CCI 公式一致
    ///          CCI = (典型价格 - N日典型价格均值) / (0.015 * N日典型价格平均绝对偏差)
    /// </summary>
    public class CCI : StgBase
    {
        public CCI()
        {
        }

        public CCI(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // CCI参数
            sd.ArgDic["period"] = 20;               // CCI计算周期
            sd.ArgDic["upper"] = 100;               // 上方阈值
            sd.ArgDic["lower"] = -100;              // 下方阈值
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["period"] = new ArgDesc() { Text = "CCI周期", Explain = "CCI计算周期，通常为20", Type = "number" };
            sd.ArgDescDic["upper"] = new ArgDesc() { Text = "上方阈值", Explain = "顺势模式下向上突破做多、向下跌破平多；反转模式下向下跌破做空", Type = "number" };
            sd.ArgDescDic["lower"] = new ArgDesc() { Text = "下方阈值", Explain = "顺势模式下向下突破做空、向上突破平空；反转模式下向上突破做多", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:顺势突破|1:超买超卖反转", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;

            // CCI颜色配置
            sd.ColorDic["sub0-CCI"] = "#2196F3";
            sd.ColorDic["sub0-Upper"] = "#F6465D";
            sd.ColorDic["sub0-Lower"] = "#0ECB81";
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
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);
            double upper = Convert.ToDouble(ArgDic["upper"]);
            double lower = Convert.ToDouble(ArgDic["lower"]);

            var q = tu.QuoteList.Last();

            // 计算CCI指标：当前K线和上一根K线的值，数据不足(预热期)时为null
            double? cci1 = null;
            double? cci2 = null;
            if (periodN > 0)
            {
                var cciList = tu.QuoteList.GetCci(periodN).ToList();
                int last = cciList.Count - 1;
                if (last >= 1)
                {
                    cci1 = cciList[last].Cci;
                    cci2 = cciList[last - 1].Cci;
                }
            }

            // 绘制CCI指标（预热期还没有值时不画）
            if (cci1.HasValue) Plot("sub0", "CCI", PlotType.LINE, cci1);
            Plot("sub0", "Upper", PlotType.XLINE, upper);
            Plot("sub0", "Lower", PlotType.XLINE, lower);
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

            if (cci1.HasValue && cci2.HasValue)
            {
                double c1 = cci1.Value;
                double c2 = cci2.Value;

                if (signalMode == 1)
                {
                    // 反转模式：离开下方超卖区做多，离开上方超买区做空
                    buySignal = c2 <= lower && c1 > lower;
                    sellSignal = c2 >= upper && c1 < upper;
                    exitLong = sellSignal;
                    exitShort = buySignal;
                }
                else
                {
                    // 顺势模式：突破上方阈值做多，持到跌回阈值以下；突破下方阈值做空，持到回升阈值以上
                    buySignal = c2 <= upper && c1 > upper;
                    exitLong = c2 >= upper && c1 < upper;
                    sellSignal = c2 >= lower && c1 < lower;
                    exitShort = c2 <= lower && c1 > lower;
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
