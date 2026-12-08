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
    /// 标准KDJ交易策略
    /// 策略逻辑：
    /// - K线上穿D线且J值从超卖区回升时做多
    /// - K线下穿D线且J值从超买区回落时做空
    /// - 支持金叉死叉、超买超卖区域过滤
    /// 指标口径：通达信/同花顺的标准KDJ（见 CalcKdj）。
    /// Skender 库里的 GetStoch 是SMA平滑的随机指标，不是KDJ，所以这里自行计算。
    /// </summary>
    public class KDJ : StgBase
    {
        public KDJ()
        {
        }

        public KDJ(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();
            
            // KDJ参数
            sd.ArgDic["kPeriod"] = 9;            // K线周期(RSV周期)
            sd.ArgDic["dPeriod"] = 3;            // D线平滑周期
            sd.ArgDic["jMultiplier"] = 3;        // J值乘数
            sd.ArgDic["overbought"] = 80;        // 超买线
            sd.ArgDic["oversold"] = 20;          // 超卖线
            sd.ArgDic["mode"] = 0;               // 交易模式
            sd.ArgDic["sendMode"] = 0;           // 发单模式
            sd.ArgDic["signalMode"] = 0;         // 信号模式
            sd.ArgDic["stopLoss"] = 5.0m;          // 止损百分比

            // 手数控制
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDic["money"] = 10000m;

            // 参数说明
            sd.ArgDescDic["kPeriod"] = new ArgDesc() { Text = "K周期", Explain = "RSV计算周期，通常为9", Type = "number" };
            sd.ArgDescDic["dPeriod"] = new ArgDesc() { Text = "D周期", Explain = "K、D线的平滑周期(通达信SMA的N)，通常为3", Type = "number" };
            sd.ArgDescDic["jMultiplier"] = new ArgDesc() { Text = "J乘数", Explain = "J值计算乘数，J=3K-2D", Type = "number" };
            sd.ArgDescDic["overbought"] = new ArgDesc() { Text = "超买线", Explain = "超买区域阈值", Type = "number" };
            sd.ArgDescDic["oversold"] = new ArgDesc() { Text = "超卖线", Explain = "超卖区域阈值", Type = "number" };
            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "模式", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDescDic["signalMode"] = new ArgDesc() { Text = "信号模式", Explain = "信号触发方式", Options = "0:金叉死叉|1:超买超卖区金叉死叉|2:J值极值反转", Type = "select" };
            sd.ArgDescDic["lotsMode"] = new ArgDesc() { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
			sd.ArgDescDic["stopLoss"] = new ArgDesc() { Text = "止损%", Explain = "固定止损百分比，0为不启用", Type = "number" };

            sd.ArgDescDic["lots"] = new ArgDesc() { Text = "手数", Explain = "固定手数", Type = "number" };

            sd.ArgDescDic["money"] = new ArgDesc() { Text = "金额", Explain = "固定金额", Type = "number" };

            sd.MaxSymbolNum = 1000;
            sd.UseGlobalCalc = 0;
            sd.SubChartNum = 1;
            
            // KDJ颜色配置
            sd.ColorDic["sub0-K"] = "#F6465D";
            sd.ColorDic["sub0-D"] = "#F0B90B";
            sd.ColorDic["sub0-J"] = "#0ECB81";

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
            
            int kPeriod = Convert.ToInt32(ArgDic["kPeriod"]);
            int dPeriod = Convert.ToInt32(ArgDic["dPeriod"]);
            
            if (tu.QuoteList.Count < kPeriod + dPeriod + 1) return;

            int mode = Convert.ToInt32(ArgDic["mode"]);
            int sendMode = Convert.ToInt32(ArgDic["sendMode"]);
            int signalMode = Convert.ToInt32(ArgDic["signalMode"]);
            int overbought = Convert.ToInt32(ArgDic["overbought"]);
            int oversold = Convert.ToInt32(ArgDic["oversold"]);

            var q = tu.QuoteList.Last();

            // 计算KDJ指标（标准口径）
            int jMultiplier = Convert.ToInt32(ArgDic["jMultiplier"]);
            CalcKdj(tu.QuoteList, kPeriod, dPeriod, out var k2, out var d2, out var k1, out var d1);
            if (!k1.HasValue || !d1.HasValue || !k2.HasValue || !d2.HasValue) return;

            double j1 = jMultiplier * k1.Value - (jMultiplier - 1) * d1.Value;
            double j2 = jMultiplier * k2.Value - (jMultiplier - 1) * d2.Value;

            // 绘制KDJ指标
            Plot("sub0", "K", PlotType.LINE, k1);
            Plot("sub0", "D", PlotType.LINE, d1);
            Plot("sub0", "J", PlotType.LINE, j1);

            // 计算手数
            var num = Convert.ToDecimal(ArgDic["lots"]);
            var lotsMode = Convert.ToInt32(ArgDic["lotsMode"]);
            if (lotsMode == 1)
            {
                var sym = GetSymbol(tu.MktSymbol);
                num = (Convert.ToDecimal(ArgDic["money"]) / (q.Close * sym.multiplier * sym.margin_ratio));
                if (sym.symbol_type == (int)SymbolType.COIN)
                {
                    if (sym.scale <= 0)
                    {
                        num = 0;
                    }
                    else
                    {
                        num = (int)(num * sym.scale) / (decimal)sym.scale;
                    }
                }
                else
                {
                    num = (int)num;
                }
            }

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

            // 信号判断
            bool buySignal = false;
            bool sellSignal = false;

            switch (signalMode)
            {
                case 0:
                    // 模式0：标准金叉死叉
                    // K上穿D做多
                    buySignal = k2 <= d2 && k1 > d1;
                    // K下穿D做空
                    sellSignal = k2 >= d2 && k1 < d1;
                    break;

                case 1:
                    // 模式1：超买超卖区金叉死叉
                    // 超卖区K上穿D做多
                    buySignal = k2 <= d2 && k1 > d1 && k1 < oversold;
                    // 超买区K下穿D做空
                    sellSignal = k2 >= d2 && k1 < d1 && k1 > overbought;
                    break;

                case 2:
                    // 模式2：J值极值反转
                    // J值从超卖区(<0)回升做多
                    buySignal = j2 < 0 && j1 >= 0;
                    // J值从超买区(>100)回落做空
                    sellSignal = j2 > 100 && j1 <= 100;
                    break;
            }

            // 交易逻辑
            if (s.Status == 0)
            {
                // 空仓状态：寻找入场信号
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
                    var oriNum = s.Num;
                    Trade(tu.MktSymbol, OrderType.SELL_TO_COVER, q.Close, oriNum, period, sendMode);
                    s.Status = 0; s.Num = 0; s.EntryPrice = 0;
                    return;
                }

                // 多头持仓：死叉平仓
                bool exitSignal = false;
                
                switch (signalMode)
                {
                    case 0:
                    case 1:
                        // K下穿D平仓
                        exitSignal = k2 >= d2 && k1 < d1;
                        break;
                    case 2:
                        // J值进入超买区(>100)平仓
                        exitSignal = j1 > 100;
                        break;
                }

                if (exitSignal)
                {
                    var oriNum = s.Num;
                    Trade(tu.MktSymbol, OrderType.SELL_TO_COVER, q.Close, oriNum, period, sendMode);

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
                    var oriNum2 = s.Num;
                    Trade(tu.MktSymbol, OrderType.BUY_TO_COVER, q.Close, oriNum2, period, sendMode);
                    s.Status = 0; s.Num = 0; s.EntryPrice = 0;
                    return;
                }

                // 空头持仓：金叉平仓
                bool exitSignal = false;
                
                switch (signalMode)
                {
                    case 0:
                    case 1:
                        // K上穿D平仓
                        exitSignal = k2 <= d2 && k1 > d1;
                        break;
                    case 2:
                        // J值进入超卖区(<0)平仓
                        exitSignal = j1 < 0;
                        break;
                }

                if (exitSignal)
                {
                    var oriNum = s.Num;
                    Trade(tu.MktSymbol, OrderType.BUY_TO_COVER, q.Close, oriNum, period, sendMode);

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
        /// 标准KDJ（通达信/同花顺口径）：
        ///   RSV = (收盘价 - N日内最低价) / (N日内最高价 - N日内最低价) * 100
        ///   K = (RSV + (M-1)*上一根K) / M     即通达信 SMA(RSV,M,1)
        ///   D = (K   + (M-1)*上一根D) / M     即通达信 SMA(K,M,1)
        /// 第一根有RSV的K线上 K=D=RSV；N日内最高价等于最低价时RSV沿用上一根的值（首根取50）。
        /// 输出最近两根的K、D值，数据不足时为null。
        /// </summary>
        private static void CalcKdj(List<SkQuote> quotes, int n, int m,
            out double? kPrev, out double? dPrev, out double? k, out double? d)
        {
            kPrev = null;
            dPrev = null;
            k = null;
            d = null;
            if (n <= 0 || m <= 0 || quotes.Count < n) return;

            double lastRsv = 50;
            for (int i = n - 1; i < quotes.Count; i++)
            {
                decimal hh = quotes[i].High;
                decimal ll = quotes[i].Low;
                for (int j = i - n + 1; j < i; j++)
                {
                    if (quotes[j].High > hh) hh = quotes[j].High;
                    if (quotes[j].Low < ll) ll = quotes[j].Low;
                }

                decimal range = hh - ll;
                double rsv = range > 0 ? (double)((quotes[i].Close - ll) / range) * 100d : lastRsv;
                lastRsv = rsv;

                kPrev = k;
                dPrev = d;
                k = k == null ? rsv : (rsv + (m - 1) * k.Value) / m;
                d = d == null ? k.Value : (k.Value + (m - 1) * d.Value) / m;
            }
        }
    }
}
