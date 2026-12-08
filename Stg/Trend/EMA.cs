using Common;
using Model;
using Skender.Stock.Indicators;
using stgInterface;
using System;
using System.Collections.Generic;
using System.Linq;
using static Model.EnumDef;

namespace QjySDK.Stg
{
    /// <summary>
    /// 标准EMA交易策略
    /// 策略逻辑：
    /// 1. 使用快速EMA和慢速EMA的交叉作为交易信号
    /// 2. 快线上穿慢线时做多，快线下穿慢线时做空
    /// 3. 支持趋势过滤：可选使用更长周期EMA作为趋势判断
    /// 4. 支持止损止盈设置
    /// </summary>
    public class EMA : StgBase
    {
        private Dictionary<string, TradeState> _stateDict = new Dictionary<string, TradeState>();

        private int _fastPeriod;
        private int _slowPeriod;
        private int _trendPeriod;
        private bool _useTrendFilter;
        private decimal _stopLossPercent;
        private decimal _takeProfitPercent;
        private int _mode;
        private int _sendMode;
        public EMA()
        {
        }

        public EMA(string id) : base(id)
        {
        }

        public override StgDesc GetStgDesc()
        {
            var sd = new StgDesc();
            sd.MaxSymbolNum = 1000;
            sd.SubChartNum = 0;
            sd.UseGlobalCalc = 0;

            sd.ArgDescDic["FastPeriod"] = new ArgDesc { Text = "快线周期", Explain = "快速EMA的计算周期", Type = "number" };
            sd.ArgDic["FastPeriod"] = 12;

            sd.ArgDescDic["SlowPeriod"] = new ArgDesc { Text = "慢线周期", Explain = "慢速EMA的计算周期", Type = "number" };
            sd.ArgDic["SlowPeriod"] = 26;

            sd.ArgDescDic["TrendPeriod"] = new ArgDesc { Text = "趋势周期", Explain = "趋势判断EMA的计算周期（建议远大于慢线周期，避免与交叉信号瞬时位置冲突）", Type = "number" };
            sd.ArgDic["TrendPeriod"] = 100;

            sd.ArgDescDic["UseTrendFilter"] = new ArgDesc { Text = "启用趋势过滤", Explain = "是否使用趋势EMA过滤信号(1=启用,0=禁用)", Options = "0:禁用|1:启用", Type = "bool" };
            sd.ArgDic["UseTrendFilter"] = 1;

            sd.ArgDescDic["StopLossPercent"] = new ArgDesc { Text = "止损百分比", Explain = "止损百分比(如2表示2%)", Type = "number" };
            sd.ArgDic["StopLossPercent"] = 5.0;

            sd.ArgDescDic["TakeProfitPercent"] = new ArgDesc { Text = "止盈百分比", Explain = "止盈百分比(如5表示5%)", Type = "number" };
            sd.ArgDic["TakeProfitPercent"] = 10.0;

            sd.ArgDescDic["mode"] = new ArgDesc() { Text = "交易方向", Explain = "交易方向控制", Options = "0:双向|1:仅做多|2:仅做空", Type = "select" };
            sd.ArgDic["mode"] = 0;
            sd.ArgDescDic["sendMode"] = new ArgDesc() { Text = "发单模式", Explain = "下单执行时机", Options = "0:立即|1:下个开盘", Type = "select" };
            sd.ArgDic["sendMode"] = 0;
            sd.ArgDescDic["lotsMode"] = new ArgDesc { Text = "手数模式", Explain = "手数计算方式", Options = "0:固定手数|1:固定金额", Type = "select" };
            sd.ArgDic["lotsMode"] = 1;
            sd.ArgDescDic["lots"] = new ArgDesc { Text = "手数", Explain = "固定手数数量", Type = "number" };
            sd.ArgDic["lots"] = 1.0m;
            sd.ArgDescDic["money"] = new ArgDesc { Text = "金额", Explain = "固定金额数量", Type = "number" };
            sd.ArgDic["money"] = 10000m;

            sd.ColorDic["main-EMA_Fast"] = "#FF5722";
            sd.ColorDic["main-EMA_Slow"] = "#4ECDC4";
            sd.ColorDic["main-EMA_Trend"] = "#FF9800";

            return sd;
        }

        private void InitParams()
        {
            _fastPeriod = Convert.ToInt32(ArgDic["FastPeriod"]);
            _slowPeriod = Convert.ToInt32(ArgDic["SlowPeriod"]);
            _trendPeriod = Convert.ToInt32(ArgDic["TrendPeriod"]);
            _useTrendFilter = Convert.ToInt32(ArgDic["UseTrendFilter"]) == 1;
            _stopLossPercent = Convert.ToDecimal(ArgDic["StopLossPercent"]);
            _takeProfitPercent = Convert.ToDecimal(ArgDic["TakeProfitPercent"]);
            _mode = Convert.ToInt32(ArgDic["mode"]);
            _sendMode = Convert.ToInt32(ArgDic["sendMode"]);
        }

        public override void OnBar(Period period, TableUnit tu, bool isFinal, SkQuote tq)
        {
            base.OnBar(period, tu, isFinal, tq);
            if (!isFinal) return;

            if (ArgDic == null) return;

            InitParams();

            var quotes = tu.QuoteList;
            int minBars = Math.Max(_slowPeriod, _trendPeriod) + 5;
            if (quotes == null || quotes.Count < minBars) return;

            var stateKey = tu.GetStateKey();
            if (!_stateDict.ContainsKey(stateKey))
            {
                _stateDict[stateKey] = new TradeState();
            }
            var state = _stateDict[stateKey];

            var emaFastList = quotes.GetEma(_fastPeriod).ToList();
            var emaSlowList = quotes.GetEma(_slowPeriod).ToList();
            var emaTrendList = _useTrendFilter ? quotes.GetEma(_trendPeriod).ToList() : null;

            int lastIdx = quotes.Count - 1;
            int prevIdx = lastIdx - 1;

            var emaFastCurr = emaFastList[lastIdx].Ema;
            var emaSlowCurr = emaSlowList[lastIdx].Ema;
            var emaFastPrev = emaFastList[prevIdx].Ema;
            var emaSlowPrev = emaSlowList[prevIdx].Ema;
            var emaTrendCurr = emaTrendList?[lastIdx].Ema;
            var emaTrendPrev = emaTrendList?[prevIdx].Ema;

            if (!emaFastCurr.HasValue || !emaSlowCurr.HasValue ||
                !emaFastPrev.HasValue || !emaSlowPrev.HasValue) return;

            Plot("main", "EMA_Fast", PlotType.CURVE, emaFastCurr);
            Plot("main", "EMA_Slow", PlotType.CURVE, emaSlowCurr);
            if (_useTrendFilter && emaTrendCurr.HasValue)
            {
                Plot("main", "EMA_Trend", PlotType.CURVE, emaTrendCurr);
            }

            var q = quotes.Last();
            decimal currentPrice = q.Close;

            if (state.HasPosition)
            {
                bool shouldClose = CheckStopLossOrTakeProfit(state, currentPrice);
                if (shouldClose)
                {
                    ClosePosition(state, tu.MktSymbol, currentPrice, period);
                    return;
                }

                bool crossDown = emaFastPrev > emaSlowPrev && emaFastCurr <= emaSlowCurr;
                bool crossUp = emaFastPrev < emaSlowPrev && emaFastCurr >= emaSlowCurr;

                if (state.IsLong && crossDown)
                {
                    ClosePosition(state, tu.MktSymbol, currentPrice, period);
                }
                else if (!state.IsLong && crossUp)
                {
                    ClosePosition(state, tu.MktSymbol, currentPrice, period);
                }
            }
            else
            {
                bool crossUp = emaFastPrev < emaSlowPrev && emaFastCurr >= emaSlowCurr;
                bool crossDown = emaFastPrev > emaSlowPrev && emaFastCurr <= emaSlowCurr;

                // 趋势过滤：用趋势EMA自身斜率，而非close瞬时位置，避免与交叉bar的close噪声冲突
                bool trendAllowLong = !_useTrendFilter || (emaTrendCurr.HasValue && emaTrendPrev.HasValue && emaTrendCurr.Value > emaTrendPrev.Value);
                bool trendAllowShort = !_useTrendFilter || (emaTrendCurr.HasValue && emaTrendPrev.HasValue && emaTrendCurr.Value < emaTrendPrev.Value);

                if (crossUp && trendAllowLong && _mode != 2)
                {
                    OpenLongPosition(state, tu.MktSymbol, currentPrice, period);
                }
                else if (crossDown && trendAllowShort && _mode != 1)
                {
                    OpenShortPosition(state, tu.MktSymbol, currentPrice, period);
                }
            }
        }

        private bool CheckStopLossOrTakeProfit(TradeState state, decimal currentPrice)
        {
            if (!state.HasPosition) return false;

            decimal pnlPercent;
            if (state.IsLong)
            {
                pnlPercent = (currentPrice - state.EntryPrice) / state.EntryPrice * 100;
            }
            else
            {
                pnlPercent = (state.EntryPrice - currentPrice) / state.EntryPrice * 100;
            }

            if (pnlPercent <= -_stopLossPercent)
            {
                return true;
            }

            if (pnlPercent >= _takeProfitPercent)
            {
                return true;
            }

            return false;
        }

        private void OpenLongPosition(TradeState state, string mktSymbol, decimal price, Period period)
        {
            var num = CalculateLots(mktSymbol, price);
            if (num > 0) // 买不起一手时不建仓
            {
                Trade(mktSymbol, OrderType.BUY, price, num, period, _sendMode);
                state.HasPosition = true;
                state.IsLong = true;
                state.EntryPrice = price;
                state.PositionSize = num;
            }
        }

        private void OpenShortPosition(TradeState state, string mktSymbol, decimal price, Period period)
        {
            var num = CalculateLots(mktSymbol, price);
            if (num > 0) // 买不起一手时不建仓
            {
                Trade(mktSymbol, OrderType.SELL, price, num, period, _sendMode);
                state.HasPosition = true;
                state.IsLong = false;
                state.EntryPrice = price;
                state.PositionSize = num;
            }
        }

        private void ClosePosition(TradeState state, string mktSymbol, decimal price, Period period)
        {
            if (state.IsLong)
            {
                Trade(mktSymbol, OrderType.SELL_TO_COVER, price, state.PositionSize, period, _sendMode);
            }
            else
            {
                Trade(mktSymbol, OrderType.BUY_TO_COVER, price, state.PositionSize, period, _sendMode);
            }

            state.HasPosition = false;
            state.IsLong = false;
            state.EntryPrice = 0;
            state.PositionSize = 0;
        }

        private decimal CalculateLots(string mktSymbol, decimal price)
        {
            var num = Convert.ToDecimal(ArgDic["lots"]);
            var lotsMode = Convert.ToInt32(ArgDic["lotsMode"]);
            if (lotsMode == 1)
            {
                var sym = GetSymbol(mktSymbol);
                num = (Convert.ToDecimal(ArgDic["money"]) / (price * sym.multiplier * sym.margin_ratio));
                if (sym.symbol_type == (int)SymbolType.COIN)
                {
                    if (sym.scale <= 0) return 0;
                    num = (int)(num * sym.scale) / (decimal)sym.scale;
                }
                else
                    num = (int)num;
            }
            return num;
        }

        private class TradeState
        {
            public bool HasPosition { get; set; } = false;
            public bool IsLong { get; set; } = false;
            public decimal EntryPrice { get; set; } = 0;
            public decimal PositionSize { get; set; } = 0;
        }
    }
}
