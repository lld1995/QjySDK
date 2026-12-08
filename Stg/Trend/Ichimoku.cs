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
    /// 标准Ichimoku交易策略（一目均衡表）
    /// 策略逻辑：
    /// - 模式0：转换线上穿基准线（金叉）做多、下穿基准线（死叉）做空
    /// - 模式1：收盘价上穿云层上沿做多、下穿云层下沿做空
    /// - 模式2：转换线与基准线交叉，且做多要求收盘价在云层上方、做空要求收盘价在云层下方
    /// - 出场信号与开仓信号相反
    /// 指标口径：Skender.Stock.Indicators 的 GetIchimoku，一目均衡表：
    ///          转换线 = N日内(最高价+最低价)/2，基准线 = M日内(最高价+最低价)/2，
    ///          先行带A = (转换线+基准线)/2、先行带B = P日内(最高价+最低价)/2，两者均应前移M根；
    ///          库不做前移位移，当前K线(索引i)上方的云取 list[i-M] 那一根的先行带值，
    ///          迟行带(ChikouSpan)在最近M根上恒为null，不使用
    /// </summary>
    public class Ichimoku : StgBase
    {
        public Ichimoku()
        {
        }

        public Ichimoku(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();

            // Ichimoku参数
            sd.ArgDic["tenkanPeriod"] = 9;          // 转换线周期
            sd.ArgDic["kijunPeriod"] = 26;          // 基准线周期(同时也是云层位移周期)
            sd.ArgDic["senkouBPeriod"] = 52;        // 先行带B周期
            sd.ArgDic["mode"] = 0;                  // 交易模式
            sd.ArgDic["sendMode"] = 0;              // 发单模式
            sd.ArgDic["signalMode"] = 0;            // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;           // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["tenkanPeriod"] = new ArgDesc() { Text = "转换线周期", Explain = "转换线的计算周期，通常为9", Type = "number" };
            sd.ArgDescDic["kijunPeriod"] = new ArgDesc() { Text = "基准线周期", Explain = "基准线的计算周期，通常为26，同时也是云层的位移周期", Type = "number" };
            sd.ArgDescDic["senkouBPeriod"] = new ArgDesc() { Text = "先行带B周期", Explain = "先行带B的计算周期，通常为52", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:转换线基准线交叉|1:云层突破|2:交叉且价格在云层外", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };
            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };
            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 0;

            // Ichimoku颜色配置
            sd.ColorDic["main-Tenkan"] = "#2196F3";
            sd.ColorDic["main-Kijun"] = "#F6465D";
            sd.ColorDic["main-SenkouA"] = "#0ECB81";
            sd.ColorDic["main-SenkouB"] = "#FF9800";

            return sd;
        }

        /// <summary>库返回的一目均衡表各线是 decimal?，统一转成 double?（未就绪时仍为 null）。</summary>
        private static double? ToDouble(decimal? v)
        {
            return v.HasValue ? (double)v.Value : (double?)null;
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

            int tenkanPeriod = Convert.ToInt32(ArgDic["tenkanPeriod"]);
            int kijunPeriod = Convert.ToInt32(ArgDic["kijunPeriod"]);
            int senkouBPeriod = Convert.ToInt32(ArgDic["senkouBPeriod"]);
            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);

            var q = tu.QuoteList.Last();

            // 计算一目均衡表：当前K线和上一根K线的转换线/基准线及云层，数据不足(预热期)时为null
            double? tenkan1 = null;
            double? tenkan2 = null;
            double? kijun1 = null;
            double? kijun2 = null;
            // 当前K线及其上一根K线上方的云（先行带无向前位移，取 i-kijunPeriod 那一根的值）
            double? cloudTop1 = null;
            double? cloudBottom1 = null;
            double? cloudTop2 = null;
            double? cloudBottom2 = null;
            // 当前K线上方云层的先行带原始值（用于绘图）
            double? senkouA1 = null;
            double? senkouB1 = null;
            if (tenkanPeriod > 0 && kijunPeriod > 0 && senkouBPeriod > 0)
            {
                var ichiList = tu.QuoteList.GetIchimoku(tenkanPeriod, kijunPeriod, senkouBPeriod).ToList();
                int last = ichiList.Count - 1;
                if (last >= 1)
                {
                    tenkan1 = ToDouble(ichiList[last].TenkanSen);
                    tenkan2 = ToDouble(ichiList[last - 1].TenkanSen);
                    kijun1 = ToDouble(ichiList[last].KijunSen);
                    kijun2 = ToDouble(ichiList[last - 1].KijunSen);

                    // 当前K线(索引last)上方的云取 list[last-kijunPeriod]，上一根取 list[last-1-kijunPeriod]
                    int c1 = last - kijunPeriod;
                    int c2 = last - 1 - kijunPeriod;
                    if (c1 >= 0)
                    {
                        var a1 = ichiList[c1].SenkouSpanA;
                        var b1 = ichiList[c1].SenkouSpanB;
                        if (a1.HasValue && b1.HasValue)
                        {
                            senkouA1 = (double)a1.Value;
                            senkouB1 = (double)b1.Value;
                            cloudTop1 = (double)Math.Max(a1.Value, b1.Value);
                            cloudBottom1 = (double)Math.Min(a1.Value, b1.Value);
                        }
                    }
                    if (c2 >= 0)
                    {
                        var a2 = ichiList[c2].SenkouSpanA;
                        var b2 = ichiList[c2].SenkouSpanB;
                        if (a2.HasValue && b2.HasValue)
                        {
                            cloudTop2 = (double)Math.Max(a2.Value, b2.Value);
                            cloudBottom2 = (double)Math.Min(a2.Value, b2.Value);
                        }
                    }
                }
            }

            // 绘制一目均衡表（SenkouA/SenkouB画的是当前K线上方的云，即位移后的值）
            if (tenkan1.HasValue) Plot("main", "Tenkan", PlotType.LINE, tenkan1);
            if (kijun1.HasValue) Plot("main", "Kijun", PlotType.LINE, kijun1);
            if (senkouA1.HasValue) Plot("main", "SenkouA", PlotType.LINE, senkouA1);
            if (senkouB1.HasValue) Plot("main", "SenkouB", PlotType.LINE, senkouB1);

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

            if (tu.QuoteList.Count >= 2)
            {
                double close1 = (double)q.Close;
                double close2 = (double)tu.QuoteList[tu.QuoteList.Count - 2].Close;

                // 转换线上穿基准线为金叉，下穿基准线为死叉（两条线都就绪才有效）
                bool tkGolden = false;
                bool tkDeath = false;
                if (tenkan1.HasValue && tenkan2.HasValue && kijun1.HasValue && kijun2.HasValue)
                {
                    tkGolden = tenkan2.Value <= kijun2.Value && tenkan1.Value > kijun1.Value;
                    tkDeath = tenkan2.Value >= kijun2.Value && tenkan1.Value < kijun1.Value;
                }

                // 收盘价上穿云层上沿、下穿云层下沿（当前与上一根的云都就绪才有效）
                bool breakUp = false;
                bool breakDown = false;
                if (cloudTop1.HasValue && cloudTop2.HasValue && cloudBottom1.HasValue && cloudBottom2.HasValue)
                {
                    breakUp = close2 <= cloudTop2.Value && close1 > cloudTop1.Value;
                    breakDown = close2 >= cloudBottom2.Value && close1 < cloudBottom1.Value;
                }

                // 交叉时收盘价相对当前K线上方云层的位置（模式2用）
                bool aboveCloud = cloudTop1.HasValue && close1 > cloudTop1.Value;
                bool belowCloud = cloudBottom1.HasValue && close1 < cloudBottom1.Value;

                if (signalMode == 1)
                {
                    // 模式1：收盘价上穿云层做多，下穿云层做空
                    buySignal = breakUp;
                    sellSignal = breakDown;
                }
                else if (signalMode == 2)
                {
                    // 模式2：转换线基准线交叉，且做多要求收盘价在云层上方、做空要求在云层下方
                    buySignal = tkGolden && aboveCloud;
                    sellSignal = tkDeath && belowCloud;
                }
                else
                {
                    // 模式0：转换线上穿基准线做多，下穿基准线做空
                    buySignal = tkGolden;
                    sellSignal = tkDeath;
                }

                // 出场：与开仓信号相反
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
