using Common;
using Model;
using QjySDK.Stg;
using stgInterface;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;
using static Model.EnumDef;

namespace QjySDK.Tests
{
    /// <summary>
    /// 全策略巡检：所有策略用缓存K线逐根回放，按成交序列检查硬性不变量。
    /// SDK 的 StgBase.Trade 只记录成交不做记账，所以这里从成交序列回放真实持仓：
    ///   零手数      —— 下单数量 &lt;= 0
    ///   平仓超持仓  —— 平仓量大于当时真实持仓（策略记账与真实持仓错位，线上会被框架截断，剩余仓位失管）
    ///   多空对锁    —— 持有多仓时反向开空 / 持有空仓时反向开多（框架多空分开记账，会形成永不结算的锁仓）
    ///   漏仓        —— 策略自己 Plot 的持仓与回放出的真实持仓逐根不一致
    ///   逐根异常    —— OnBar 抛异常（引擎只打印不中断，表现为策略静默失效）
    /// </summary>
    public class StrategySweepTests
    {
        private readonly ITestOutputHelper _output;

        public StrategySweepTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static readonly (string name, string rawSymbol)[] AllSymbols = new[]
        {
            ("宝丰能源", "STOCK_SPOT_SHSE.600989"),
            ("ETHUSDT永续", "COIN_FUTURES_ETHUSDT"),
            ("XAUUSDT永续", "COIN_FUTURES_XAUUSDT"),
            ("LTCUSDT永续", "COIN_FUTURES_LTCUSDT"),
            ("生猪2605", "FUTURES_FUTURES_DCE.lh2605"),
            ("燃油2605", "FUTURES_FUTURES_SHFE.fu2605"),
            ("豆粕2605", "FUTURES_FUTURES_DCE.m2605"),
            ("厦门钨业", "STOCK_SPOT_SHSE.600549"),
            ("玉米2605", "FUTURES_FUTURES_DCE.c2605"),
            ("中钨高新", "STOCK_SPOT_SZSE.000657"),
            ("华泰柏瑞沪深300ETF", "STOCK_SPOT_SHSE.510300"),
            ("特变电工", "STOCK_SPOT_SHSE.600089"),
            ("信维通信", "STOCK_SPOT_SZSE.300136"),
            ("云图控股", "STOCK_SPOT_SZSE.002539"),
            ("招商证券", "STOCK_SPOT_SHSE.600999"),
            ("贵研铂业", "STOCK_SPOT_SHSE.600459"),
            ("奥普光电", "STOCK_SPOT_SZSE.002338"),
            ("吉大正元", "STOCK_SPOT_SZSE.003029"),
            ("三江购物", "STOCK_SPOT_SHSE.601116"),
            ("华鑫股份", "STOCK_SPOT_SHSE.600621"),
            ("易方达创业板ETF", "STOCK_SPOT_SZSE.159915"),
            ("华安黄金易ETF", "STOCK_SPOT_SHSE.518880"),
            ("三六零", "STOCK_SPOT_SHSE.601360"),
            ("华夏中证动漫游戏ETF", "STOCK_SPOT_SZSE.159869"),
            ("陕国投A", "STOCK_SPOT_SZSE.000563"),
            ("国泰上证综合交易ETF", "STOCK_SPOT_SHSE.510760"),
            ("苏垦农发", "STOCK_SPOT_SHSE.601952"),
            ("江特电机", "STOCK_SPOT_SZSE.002176"),
            ("金桥信息", "STOCK_SPOT_SHSE.603918"),
            ("鸿博股份", "STOCK_SPOT_SZSE.002229"),
            ("红宝丽", "STOCK_SPOT_SZSE.002165"),
            ("酒鬼酒", "STOCK_SPOT_SZSE.000799"),
            ("北方稀土", "STOCK_SPOT_SHSE.600111"),
            ("中国软件", "STOCK_SPOT_SHSE.600536"),
            ("深信服", "STOCK_SPOT_SZSE.300454"),
            ("东江环保", "STOCK_SPOT_SZSE.002672"),
            ("中航成飞", "STOCK_SPOT_SZSE.302132"),
            ("三变科技", "STOCK_SPOT_SZSE.002112"),
            ("拓维信息", "STOCK_SPOT_SZSE.002261"),
            ("通宇通讯", "STOCK_SPOT_SZSE.002792"),
        };

        // 多品种策略（UseGlobalCalc=1）用同板块的A股（钨/稀土/锂/化工），两两有相关性，配对/价差类策略才有机会触发
        private static readonly string[] MultiSymbols = new[]
        {
            "STOCK_SPOT_SHSE.600549", "STOCK_SPOT_SZSE.000657", "STOCK_SPOT_SHSE.600111",
            "STOCK_SPOT_SZSE.002176", "STOCK_SPOT_SHSE.600989", "STOCK_SPOT_SHSE.600089",
        };

        private const int DailyBars = 365;

        // 15分钟周期巡检用的小样本：有15M缓存的品种，含买不起一手的 lh2605 / 300454
        private static readonly (string name, string rawSymbol)[] IntradaySymbols = new[]
        {
            ("宝丰能源", "STOCK_SPOT_SHSE.600989"),
            ("生猪2605", "FUTURES_FUTURES_DCE.lh2605"),
            ("燃油2605", "FUTURES_FUTURES_SHFE.fu2605"),
            ("豆粕2605", "FUTURES_FUTURES_DCE.m2605"),
            ("玉米2605", "FUTURES_FUTURES_DCE.c2605"),
            ("华泰柏瑞沪深300ETF", "STOCK_SPOT_SHSE.510300"),
            ("深信服", "STOCK_SPOT_SZSE.300454"),
            ("中航成飞", "STOCK_SPOT_SZSE.302132"),
        };
        private const int IntradayBars = 1500;

        private static readonly (string category, string[] names)[] Categories = new[]
        {
            ("Grid", new[] { "GridTrading", "InfinityGrid", "MartingaleGrid", "TrendGrid" }),
            ("Trend", new[] { "Aberration", "Andromeda", "BBI", "DMI", "DMA", "DonchianATR", "DonchianChannel", "DualThrust", "EMA", "EMA_ADX",
                              "EMA_ADX_DI", "Ichimoku", "MACD", "MACD_Fourier", "MACross", "MomentumBreakout", "RUMI", "SAR", "SMA", "SuperTrend",
                              "TRIX", "TurtleTrading" }),
            ("Oscillator", new[] { "ARBR", "BIAS", "BOLL", "CCI", "CR", "EMV", "KDJ", "KDJV", "KDJ_ATR", "KDJ_SMA", "MFI", "MTM", "OBV", "PSY",
                                   "ROC", "RSI", "RSI_Fourier", "StochRSI", "Stochastic", "UOS", "VOL", "VR", "VWAP", "WR", "WR_Fourier" }),
            ("Pattern", new[] { "ChanLun", "ChanLunBi", "DowTheory", "ElliottWave", "MACD_ThreeRedSoldiers" }),
            ("Reversal", new[] { "AdaptiveMeanReversion", "BollingerMeanReversion", "Boll_Shadow", "DonchianReverse", "MACDDivergenceZeroCross",
                                 "MACD_Deviate", "MACD_Deviate_Boll", "PhoenixNirvana", "PhoenixReversal", "Reverse", "ReverseShadow",
                                 "RSIDivergenceMA", "RSI_Deviate", "RSI_Deviate_Boll", "StatisticalArbitrage",
                                 "TrendAwareReversalTurtleTrading", "VWAPMeanReversion", "YeShenChaoDi" }),
            ("Quant", new[] { "FourierTransform", "MultiFactor", "RSIDivergenceTrendContinuation" }),
            ("Resonance", new[] { "CCI_MACD_Fourier", "KDJ_RSI", "MACD_ADX_Resonance", "MACD_KDJ_Cross", "MultiPeriodResonance",
                                  "RSI_Boll_Fourier", "ThreeFactorResonance" }),
            ("Arbitrage", new[] { "ButterflyArbitrage", "CointegrationArbitrage", "CrossSymbolMomentum", "LeadLagArbitrage",
                                  "MeanReversionBasket", "PairTrading", "SpreadArbitrage" }),
            ("MachineLearning", new[] { "CatBoostPredict", "GBDTPredict", "LightGBMPredict", "LSTMPredict", "MLAdaptiveMeanReversion",
                                        "MLPPredict", "PCAPredict", "XGBoostPredict" }),
            ("Volatility", new[] { "ATR", "VolatilityAdaptiveTrend", "VolatilityBreakout", "VolatilityCone", "VolatilityMeanReversion" }),
        };

        private static string RawToMkt(string rawSymbol)
        {
            var strs = rawSymbol.Split(new char[] { '_' }, StringSplitOptions.RemoveEmptyEntries);
            if (strs.Length >= 3)
                return strs[1] + "_" + string.Join("_", strs, 2, strs.Length - 2);
            return rawSymbol;
        }

        [Fact]
        public void Sweep_Grid() { AssertSweep(RunCategory("Grid", AllSymbols, Period.TIME_1D, DailyBars)); }

        [Fact]
        public void Sweep_Trend() { AssertSweep(RunCategory("Trend", AllSymbols, Period.TIME_1D, DailyBars)); }

        [Fact]
        public void Sweep_Oscillator() { AssertSweep(RunCategory("Oscillator", AllSymbols, Period.TIME_1D, DailyBars)); }

        [Fact]
        public void Sweep_Pattern() { AssertSweep(RunCategory("Pattern", AllSymbols, Period.TIME_1D, DailyBars)); }

        [Fact]
        public void Sweep_Reversal() { AssertSweep(RunCategory("Reversal", AllSymbols, Period.TIME_1D, DailyBars)); }

        [Fact]
        public void Sweep_Quant() { AssertSweep(RunCategory("Quant", AllSymbols, Period.TIME_1D, DailyBars)); }

        [Fact]
        public void Sweep_Resonance() { AssertSweep(RunCategory("Resonance", AllSymbols, Period.TIME_1D, DailyBars)); }

        [Fact]
        public void Sweep_Arbitrage() { AssertSweep(RunCategory("Arbitrage", AllSymbols, Period.TIME_1D, DailyBars)); }

        [Fact]
        public void Sweep_MachineLearning() { AssertSweep(RunCategory("MachineLearning", AllSymbols.Where((s, i) => i % 4 == 0).ToArray(), Period.TIME_1D, DailyBars)); }

        [Fact]
        public void Sweep_Volatility() { AssertSweep(RunCategory("Volatility", AllSymbols, Period.TIME_1D, DailyBars)); }

        /// <summary>
        /// 15分钟周期巡检：日线干净不代表日内也干净（零振幅K线、按时间窗口开仓的逻辑只在日内周期生效）。
        /// 机器学习类逐根训练太慢，不纳入。
        /// </summary>
        [Fact]
        public void Sweep_15M()
        {
            var failures = new List<string>();
            foreach (var c in Categories.Where(c => c.category != "MachineLearning"))
                failures.AddRange(RunCategory(c.category, IntradaySymbols, Period.TIME_15M, IntradayBars));
            AssertSweep(failures);
        }

        /// <summary>
        /// 固定金额模式下金额买不起一手时（把金额设成极小），任何策略都不能发开仓单，更不能发 0 手 / 0.001 手的单子。
        /// 常规巡检只有“被测品种恰好买不起”时才会走到这条分支，这里强制所有策略（含多品种策略）都走一遍。
        /// </summary>
        [Fact]
        public void Sweep_CannotAffordNeverOpens()
        {
            var symbols = AllSymbols.Where((s, i) => i % 4 == 0).ToArray();
            SymbolLoader.PreLoad(symbols.Select(s => RawToMkt(s.rawSymbol)).ToArray());
            SymbolLoader.PreLoad(MultiSymbols.Select(RawToMkt).ToArray());

            var failures = new List<string>();
            var skipped = new List<string>();
            foreach (var c in Categories)
            {
                foreach (var name in c.names)
                {
                    var type = Resolve(name);
                    var tiny = TinyMoneyArgs(type);
                    if (tiny == null) { skipped.Add(name); continue; }

                    var stats = RunStrategy(type, symbols, Period.TIME_1D, DailyBars, tiny);
                    var opens = stats.Sum(x => x.Opens);
                    var bad = stats.Sum(x => x.BadLot) + stats.Sum(x => x.CoverExceeds);
                    _output.WriteLine($"[{name}]  开仓单:{opens}  手数不合规/平仓超持仓:{bad}  成交总数:{stats.Sum(x => x.Trades)}");
                    if (opens > 0 || bad > 0)
                        failures.Add($"{name}: 金额买不起一手时仍下单  开仓单 {opens} 笔 / 手数不合规或平仓超持仓 {bad} 笔  " +
                                     string.Join("; ", stats.SelectMany(x => x.LotSamples.Concat(x.TradeSamples)).Take(3)));
                }
            }

            _output.WriteLine("");
            _output.WriteLine($"不按金额下单、未纳入检查的策略: {(skipped.Count == 0 ? "无" : string.Join(", ", skipped))}");
            AssertSweep(failures);
        }

        /// <summary>
        /// 持仓期间手数变成 0（金额买不起一手）时，策略必须继续管理已有持仓：之后不能再开仓，该平仓时仍然要平。
        /// 反例写法是在 OnBar 里 `if (num <= 0) return;`——价格涨到买不起一手（或 ATR 放大导致风险手数为 0）后，
        /// 止盈止损全部被跳过，持仓失管。
        /// 做法：实验组回放中一出现第一笔开仓就把金额改成极小；另跑一个正常金额的对照组。
        /// 对每个品种：对照组在第一笔开仓之后平过仓，而实验组此后一笔都没平过，就判为“该平仓时未平仓”。
        /// （不要求“窗口内一定出场”，所以网格类、慢出场策略、以及测试替身不回调 OnSendOrder 导致没有止损的策略都不会误报。）
        /// </summary>
        [Fact]
        public void Sweep_ExitSurvivesZeroLot()
        {
            var failures = new List<string>();
            foreach (var c in Categories.Where(c => c.category != "MachineLearning"))
            {
                SymbolLoader.PreLoad(IntradaySymbols.Select(s => RawToMkt(s.rawSymbol)).ToArray());
                SymbolLoader.PreLoad(MultiSymbols.Select(RawToMkt).ToArray());
                foreach (var name in c.names)
                {
                    var type = Resolve(name);
                    var tiny = TinyMoneyArgs(type);
                    if (tiny == null) continue;

                    var control = RunStrategy(type, IntradaySymbols, Period.TIME_15M, IntradayBars);
                    var stats = RunStrategy(type, IntradaySymbols, Period.TIME_15M, IntradayBars, null, tiny);

                    int checkedCount = 0, stuckCount = 0;
                    var samples = new List<string>();
                    foreach (var a in stats)
                    {
                        var ctrl = control.FirstOrDefault(x => x.Symbol == a.Symbol);
                        if (ctrl == null) continue;
                        foreach (var grp in a.Trace.GroupBy(t => t.sym))
                        {
                            int openBar = grp.Min(t => t.bar); // 该品种第一笔成交（开仓）所在的bar
                            if (!ctrl.Trace.Any(t => t.sym == grp.Key && t.bar > openBar && !t.isOpen)) continue; // 对照组也没平过这一笔，无从检验
                            checkedCount++;
                            if (grp.Any(t => t.bar > openBar && !t.isOpen)) continue;
                            stuckCount++;
                            if (samples.Count < 2) samples.Add($"{grp.Key} 开仓于bar {openBar}，对照组之后平过仓，手数归零后却从未平仓");
                        }
                    }

                    var opensAfter = stats.Sum(x => x.OpensAfterStarve);
                    var bad = stats.Sum(x => x.BadLot) + stats.Sum(x => x.CoverExceeds);
                    _output.WriteLine($"[{name}]  可检验品种:{checkedCount}  手数归零后新开仓:{opensAfter}  该平仓时未平仓:{stuckCount}  手数不合规/平仓超持仓:{bad}");
                    if (opensAfter > 0 || bad > 0 || stuckCount > 0)
                        failures.Add($"{name}: 手数归零后 新开仓 {opensAfter} 笔 / 该平仓时未平仓 {stuckCount} 个品种 / 手数不合规 {bad} 笔  " + string.Join("; ", samples));
                }
            }

            AssertSweep(failures);
        }

        /// <summary>
        /// 单向模式（仅做多 / 仅做空）下，反向信号必须照样平仓。
        /// 反例写法是把“平多 + 开空”整段包在 if (mode != 1) 里：仅做多时死叉被整段跳过，开多后永远不会平仓
        /// （止损默认关闭时尤其明显）。常规巡检只跑默认的双向模式，覆盖不到这里。
        /// 做法：同一品种分别用 双向 / 仅做多 / 仅做空 回放三遍，从成交序列回放逐根持仓并切成“持仓段”；
        /// 对每个单向持仓段，在双向回放里找“同一根开仓”的那一段作对照——
        /// 双向在这根已经平仓了，单向模式即使不开反向仓，也必须在这根平掉，更晚或一直不平都判为失败。
        /// 另外以下两种情况也判为失败：
        ///   双向开过多次仓、单向模式却一次都没开过（方向判断写反，或开空条件写成了 mode == 0）；
        ///   单向模式下仍然开了反向仓（mode 参数没生效，或方向写反）。
        /// 按分类拆成多个用例：逐个出结果，中途被打断也不会前功尽弃。
        /// </summary>
        [Theory]
        [InlineData("Grid")]
        [InlineData("Trend")]
        [InlineData("Oscillator")]
        [InlineData("Pattern")]
        [InlineData("Reversal")]
        [InlineData("Quant")]
        [InlineData("Resonance")]
        [InlineData("Arbitrage")]
        [InlineData("MachineLearning")]
        [InlineData("Volatility")]
        public void Sweep_OneWayModeStillExits(string category)
        {
            // 机器学习类逐根训练很慢，只取 2 个品种
            var list = category == "MachineLearning"
                ? AllSymbols.Where((s, i) => i % 20 == 0).ToArray()
                : AllSymbols.Where((s, i) => i % 2 == 0).ToArray();
            AssertSweep(RunOneWayCheck(category, list, Period.TIME_1D, DailyBars, null));
        }

        /// <summary>
        /// 同上，但把止损止盈类参数关掉。默认参数下有的持仓先触发止损就出场了，会掩盖“反向信号不平仓”的问题
        /// （例如卖出信号平多的条件里带着 mode != 1，恰好这几段持仓都被止损提前平掉，上面那个用例就发现不了）。
        /// 关掉之后出场只剩信号出场，直接检验单向模式下反向信号是否照样平仓。机器学习类太慢，不纳入。
        /// </summary>
        [Theory]
        [InlineData("Trend")]
        [InlineData("Oscillator")]
        [InlineData("Pattern")]
        [InlineData("Reversal")]
        [InlineData("Quant")]
        [InlineData("Resonance")]
        [InlineData("Arbitrage")]
        [InlineData("Volatility")]
        public void Sweep_OneWayModeSignalExit(string category)
        {
            AssertSweep(RunOneWayCheck(category, AllSymbols.Where((s, i) => i % 2 == 0).ToArray(), Period.TIME_1D, DailyBars, NoStopArgs));
        }

        /// <summary>把止损止盈类参数关掉（按策略实际拥有的参数名）；没有这类参数的返回 null。</summary>
        private static Dictionary<string, object> NoStopArgs(Type type)
        {
            var argDic = ((StgBase)Activator.CreateInstance(type)).GetStgDesc().ArgDic;
            var args = new Dictionary<string, object>();
            foreach (var key in new[] { "stopLoss", "useStopLoss", "takeProfit", "useTakeProfit", "stopLossPercent", "takeProfitPercent" })
                if (argDic.ContainsKey(key)) args[key] = 0;
            return args.Count == 0 ? null : args;
        }

        /// <summary>单向模式检查主体：同一份行情用 双向 / 仅做多 / 仅做空 各回放一遍，返回失败清单。</summary>
        private List<string> RunOneWayCheck(string category, (string name, string rawSymbol)[] list, Period period, int bars,
            Func<Type, Dictionary<string, object>> extraArgs)
        {
            SymbolLoader.PreLoad(list.Select(s => RawToMkt(s.rawSymbol)).ToArray());
            SymbolLoader.PreLoad(MultiSymbols.Select(RawToMkt).ToArray());

            var failures = new List<string>();
            var skipped = new List<string>();
            foreach (var name in Categories.First(c => c.category == category).names)
            {
                var type = Resolve(name);
                if (!HasDirectionMode(type)) { skipped.Add(name); continue; }
                var isGlobal = ((StgBase)Activator.CreateInstance(type)).GetStgDesc().UseGlobalCalc == 1;
                var quotes = isGlobal
                    ? MultiSymbols.ToDictionary(s => RawToMkt(s), s => KlineCache.LoadFromCacheOnly(s, period, bars))
                    : list.ToDictionary(s => RawToMkt(s.rawSymbol), s => KlineCache.LoadFromCacheOnly(s.rawSymbol, period, bars));
                quotes = quotes.Where(kv => kv.Value != null && kv.Value.Count >= 60).ToDictionary(kv => kv.Key, kv => kv.Value);
                if (quotes.Count == 0) continue;

                // 同一份行情三遍：双向（对照）/ 仅做多 / 仅做空（extraArgs 三遍都带上，保证对照组口径一致）
                var bothArgs = extraArgs?.Invoke(type);
                var longArgs = WithMode(bothArgs, 1);
                var shortArgs = WithMode(bothArgs, 2);
                var runs = quotes.Keys.ToArray();
                var both = new PosRun[runs.Length];
                var lon = new PosRun[runs.Length];
                var sht = new PosRun[runs.Length];
                if (isGlobal)
                {
                    both[0] = RunPositions(type, quotes, period, bothArgs);
                    lon[0] = RunPositions(type, quotes, period, longArgs);
                    sht[0] = RunPositions(type, quotes, period, shortArgs);
                }
                else
                {
                    Parallel.For(0, runs.Length, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
                    {
                        var one = new Dictionary<string, List<SkQuote>> { [runs[i]] = quotes[runs[i]] };
                        both[i] = RunPositions(type, one, period, bothArgs);
                        lon[i] = RunPositions(type, one, period, longArgs);
                        sht[i] = RunPositions(type, one, period, shortArgs);
                    });
                }

                // [0]双向持仓段 [1]单向持仓段 [2]有对照 [3]同一根平仓 [4]单向更早 [5]单向更晚或未平 [6]无对照 [7]无对照且疑似不平仓
                var lonTally = new int[8];
                var shtTally = new int[8];
                var samples = new List<string>();
                int exc = 0, wrongDir = 0;
                for (int i = 0; i < (isGlobal ? 1 : runs.Length); i++)
                {
                    exc += lon[i].ExcBars + sht[i].ExcBars;
                    // 多品种策略一次回放覆盖全部品种，按品种逐个对照
                    foreach (var kv in both[i].Pos)
                    {
                        var label = ShortName(kv.Key);
                        CompareEpisodes(kv.Value, lon[i].Pos[kv.Key], 1, lonTally, samples, label + " 仅做多");
                        CompareEpisodes(kv.Value, sht[i].Pos[kv.Key], -1, shtTally, samples, label + " 仅做空");

                        // 单向模式不能开反向仓（方向参数写反、或者干脆没用到 mode 参数）
                        int wrong = Episodes(lon[i].Pos[kv.Key], -1).Count + Episodes(sht[i].Pos[kv.Key], 1).Count;
                        if (wrong > 0)
                        {
                            wrongDir += wrong;
                            if (samples.Count < 4) samples.Add($"{label} 单向模式下仍开了 {wrong} 段反向仓（mode 参数没生效或写反）");
                        }
                    }
                }

                _output.WriteLine($"[{name}]  仅做多 持仓段:{lonTally[1]}(双向:{lonTally[0]}) 同根平仓:{lonTally[3]} 更早:{lonTally[4]} " +
                                  $"更晚/未平:{lonTally[5]} 无对照:{lonTally[6]} 其中疑似不平仓:{lonTally[7]}  |  仅做空 持仓段:{shtTally[1]}(双向:{shtTally[0]}) " +
                                  $"同根平仓:{shtTally[3]} 更早:{shtTally[4]} 更晚/未平:{shtTally[5]} 无对照:{shtTally[6]} 其中疑似不平仓:{shtTally[7]}  |  反向仓:{wrongDir}  单向模式异常bar:{exc}");

                var bad = new List<string>();
                if (lonTally[5] > 0) bad.Add($"仅做多 未跟随平仓 {lonTally[5]} 段");
                if (shtTally[5] > 0) bad.Add($"仅做空 未跟随平仓 {shtTally[5]} 段");
                if (lonTally[7] > 0) bad.Add($"仅做多 疑似持仓不平 {lonTally[7]} 段");
                if (shtTally[7] > 0) bad.Add($"仅做空 疑似持仓不平 {shtTally[7]} 段");
                if (wrongDir > 0) bad.Add($"单向模式下开了反向仓 {wrongDir} 段");
                if (lonTally[0] >= 3 && lonTally[1] == 0) bad.Add("仅做多模式从不开仓");
                if (shtTally[0] >= 3 && shtTally[1] == 0) bad.Add("仅做空模式从不开仓");
                if (exc > 0) bad.Add($"单向模式异常 {exc} 根");
                if (bad.Count > 0) failures.Add($"{name}: {string.Join(" / ", bad)}  {string.Join("; ", samples.Take(4))}");
            }

            _output.WriteLine("");
            _output.WriteLine($"[{category}] 单向模式检查 —— {(failures.Count == 0 ? "通过" : "未通过")}");
            foreach (var f in failures) _output.WriteLine("  ✗ " + f);
            _output.WriteLine($"没有“双向/仅做多/仅做空”模式参数、未纳入检查的策略: {(skipped.Count == 0 ? "无" : string.Join(", ", skipped))}");
            return failures;
        }

        /// <summary>在参数覆盖的基础上指定交易方向（0 双向 / 1 仅做多 / 2 仅做空）。</summary>
        private static Dictionary<string, object> WithMode(Dictionary<string, object> args, int mode)
        {
            var dic = args == null ? new Dictionary<string, object>() : new Dictionary<string, object>(args);
            dic["mode"] = mode;
            return dic;
        }


        /// <summary>巡检清单必须覆盖全部具体策略，防止新增策略漏检</summary>
        [Fact]
        public void AllStrategiesAreListed()
        {
            var all = AllStrategyTypes();
            var listed = Categories.SelectMany(c => c.names).Select(Resolve).ToList();
            var missing = all.Select(t => t.Name).Except(listed.Select(t => t.Name)).OrderBy(n => n).ToList();
            var extra = listed.Select(t => t.Name).Except(all.Select(t => t.Name)).OrderBy(n => n).ToList();
            Assert.True(missing.Count == 0, "未纳入巡检的策略: " + string.Join(", ", missing));
            Assert.True(extra.Count == 0, "巡检清单里不存在的策略: " + string.Join(", ", extra));
        }

        // ==================== 巡检主体 ====================

        private static List<Type> AllStrategyTypes()
        {
            // Polymarket 专用策略（PolyStgBase 派生）不属于 bian/CSharpStg 的策略集
            return typeof(StgBase).Assembly.GetTypes()
                .Where(t => t.IsClass && !t.IsAbstract && t.IsSubclassOf(typeof(StgBase))
                            && !t.IsSubclassOf(typeof(PolyStgBase))
                            && t.GetConstructor(Type.EmptyTypes) != null)
                .OrderBy(t => t.Name)
                .ToList();
        }

        private static Type Resolve(string name)
        {
            var t = typeof(StgBase).Assembly.GetType("QjySDK.Stg." + name);
            if (t == null) throw new InvalidOperationException("找不到策略类型 QjySDK.Stg." + name);
            return t;
        }

        private sealed class RunStats
        {
            public string Symbol = "";
            public int Bars, Trades, FirstTradeBar = -1, LastTradeBar = -1;
            public int BadLot, CoverExceeds, HedgeLock, Opens;
            public readonly List<string> LotSamples = new();
            public readonly List<string> TradeSamples = new();
            public int ExcBars, SdkPlotNullBars;
            public readonly List<string> ExcSamples = new();
            public readonly Dictionary<string, int> ExcBySite = new();
            public int DesyncBars, PlotBars, FirstDesyncBar = -1;
            public decimal MaxDesync;
            public readonly List<string> DesyncSamples = new();
            public decimal Profit;
            // “手数归零”专项：第一笔开仓出现后把金额改成极小的那根bar；之后的开仓笔数；全部成交轨迹(bar, 品种, 是否开仓)
            public int StarveBar = -1, OpensAfterStarve;
            public readonly List<(int bar, string sym, bool isOpen)> Trace = new();
        }

        private static void AssertSweep(List<string> failures)
        {
            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }

        /// <summary>让金额买不起任何一手的参数（按策略实际拥有的金额类参数来设）；没有金额类参数的返回 null。</summary>
        private static Dictionary<string, object> TinyMoneyArgs(Type type)
        {
            var argDic = ((StgBase)Activator.CreateInstance(type)).GetStgDesc().ArgDic;
            var tiny = new Dictionary<string, object>();
            if (argDic.ContainsKey("money")) tiny["money"] = 0.000001m;
            if (argDic.ContainsKey("investPerGrid")) tiny["investPerGrid"] = 0.000001m;
            if (argDic.ContainsKey("maxTotalInvest")) tiny["maxTotalInvest"] = 0.000002m;
            return tiny.Count == 0 ? null : tiny;
        }

        /// <summary>回放中第一笔开仓出现后，把金额改成买不起任何一手（starveArgs 为 null 时不做）。</summary>
        private static void StarveAfterFirstOpen(StgBase stg, RunStats s, int bar, Dictionary<string, object> starveArgs)
        {
            if (starveArgs == null || s.StarveBar >= 0 || s.Opens == 0) return;
            s.StarveBar = bar;
            StgTestHelper.ApplyArgs(stg, starveArgs);
        }

        private List<string> RunCategory(string category, (string name, string rawSymbol)[] symbolList, Period period, int bars)
        {
            // 预热 Symbol 缓存（并行回放前必须完成，SymbolLoader 的缓存不是并发容器）
            SymbolLoader.PreLoad(symbolList.Select(s => RawToMkt(s.rawSymbol)).ToArray());
            SymbolLoader.PreLoad(MultiSymbols.Select(RawToMkt).ToArray());

            var failures = new List<string>();
            foreach (var name in Categories.First(c => c.category == category).names)
            {
                var type = Resolve(name);
                var stats = RunStrategy(type, symbolList, period, bars);
                PrintStrategy(type.Name, stats.Length == 1 && stats[0].Symbol == "多品种", stats, failures, period);
            }

            _output.WriteLine("");
            _output.WriteLine($"[{period} {bars}根] {category} —— {(failures.Count == 0 ? "巡检通过" : "巡检未通过")}");
            foreach (var f in failures) _output.WriteLine("  ✗ " + f);
            return failures;
        }

        /// <summary>回放一个策略：多品种策略（UseGlobalCalc=1）一次回测覆盖全部品种，其余按品种并行。</summary>
        private static RunStats[] RunStrategy(Type type, (string name, string rawSymbol)[] symbolList, Period period, int bars,
            Dictionary<string, object> argOverrides = null, Dictionary<string, object> starveArgs = null)
        {
            var isGlobal = ((StgBase)Activator.CreateInstance(type)).GetStgDesc().UseGlobalCalc == 1;
            var quotes = isGlobal
                ? MultiSymbols.ToDictionary(s => RawToMkt(s), s => KlineCache.LoadFromCacheOnly(s, period, bars))
                : symbolList.ToDictionary(s => RawToMkt(s.rawSymbol), s => KlineCache.LoadFromCacheOnly(s.rawSymbol, period, bars));
            quotes = quotes.Where(kv => kv.Value != null && kv.Value.Count >= 60).ToDictionary(kv => kv.Key, kv => kv.Value);
            if (isGlobal) return new[] { RunMulti(type, "多品种", quotes, period, argOverrides, starveArgs) };

            var keys = quotes.Keys.ToArray();
            var stats = new RunStats[keys.Length];
            Parallel.For(0, keys.Length, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
            {
                stats[i] = RunOne(type, keys[i], quotes[keys[i]], period, argOverrides, starveArgs);
            });
            return stats;
        }

        private static bool IsPosPlotName(string name)
        {
            // 词首匹配，避免把 Threshold 误当成持仓曲线
            return System.Text.RegularExpressions.Regex.IsMatch(name, @"(?:^|[_\-\s]|(?<=[a-z])(?=[A-Z]))(Pos|Lot|Hold|Net)");
        }

        /// <summary>取堆栈里第一帧落在策略类型内的位置（方法:行号）</summary>
        private static string SiteOf(Exception ex, Type stgType)
        {
            foreach (var raw in (ex.StackTrace ?? "").Split('\n'))
            {
                var line = raw.Trim();
                if (!line.Contains(stgType.Name + ".")) continue;
                var method = System.Text.RegularExpressions.Regex.Match(line, System.Text.RegularExpressions.Regex.Escape(stgType.Name) + @"\.([A-Za-z_0-9]+)\(").Groups[1].Value;
                var lineNo = System.Text.RegularExpressions.Regex.Match(line, @":line (\d+)").Groups[1].Value;
                return method + (lineNo.Length > 0 ? ":" + lineNo : "");
            }
            return "(非策略帧) " + (ex.StackTrace ?? "").Split('\n').FirstOrDefault()?.Trim();
        }

        private static void ReplayTrades(IEnumerable<RemoteTradeRecord> barTrades, Dictionary<string, (decimal l, decimal sh)> pos, RunStats s, int bar)
        {
            foreach (var t in barTrades)
            {
                s.Trades++;
                bool isOpen = t.OT == OrderType.BUY || t.OT == OrderType.SELL;
                if (isOpen) s.Opens++;
                if (s.StarveBar >= 0 && bar > s.StarveBar && isOpen) s.OpensAfterStarve++;
                s.Trace.Add((bar, t.MktSymbol, isOpen));
                if (s.TradeSamples.Count < 6) s.TradeSamples.Add($"{t.MktSymbol} bar {bar} {t.OT} {t.Num:0.####}手");
                if (s.FirstTradeBar < 0) s.FirstTradeBar = bar;
                s.LastTradeBar = bar;
                if (!IsLotValid(t, out var lotIssue))
                {
                    s.BadLot++;
                    if (s.LotSamples.Count < 3) s.LotSamples.Add($"bar {bar} {t.OT} {t.Num:0.####}手 ({lotIssue})");
                }

                if (!pos.TryGetValue(t.MktSymbol, out var p)) p = (0m, 0m);
                switch (t.OT)
                {
                    case OrderType.BUY:
                        if (p.sh > 0) s.HedgeLock++;
                        p.l += t.Num;
                        break;
                    case OrderType.SELL:
                        if (p.l > 0) s.HedgeLock++;
                        p.sh += t.Num;
                        break;
                    case OrderType.SELL_TO_COVER:
                        if (t.Num > p.l + 0.0000001m) s.CoverExceeds++;
                        p.l = Math.Max(0m, p.l - t.Num);
                        break;
                    case OrderType.BUY_TO_COVER:
                        if (t.Num > p.sh + 0.0000001m) s.CoverExceeds++;
                        p.sh = Math.Max(0m, p.sh - t.Num);
                        break;
                }
                pos[t.MktSymbol] = p;
            }
        }

        /// <summary>手数是否合规：&gt;0；非币种必须是整数手；币种必须是 1/scale 的整数倍。</summary>
        private static bool IsLotValid(RemoteTradeRecord t, out string issue)
        {
            issue = "";
            if (t.Num <= 0)
            {
                issue = "0手";
                return false;
            }
            var sym = SymbolLoader.Load(t.MktSymbol);
            if (sym.symbol_type == (int)SymbolType.COIN)
            {
                if (sym.scale > 0 && Math.Abs(t.Num * sym.scale - Math.Round(t.Num * sym.scale)) > 0.000001m)
                {
                    issue = $"不是1/{sym.scale}的整数倍";
                    return false;
                }
                return true;
            }
            if (Math.Abs(t.Num - Math.Round(t.Num)) > 0.0000001m)
            {
                issue = "非整数手";
                return false;
            }
            return true;
        }

        private static void RecordErrors(List<Exception> errors, RunStats s, Type stgType, int bar)
        {
            foreach (var ex in errors)
            {
                // SDK 测试替身的 Plot 对空值直接强转 decimal 会抛异常（线上 StgBase.Plot 有 val.HasValue 保护），
                // 这是替身特有的假象，只统计不算策略问题
                if ((ex.StackTrace ?? "").Contains("StgBase.Plot"))
                {
                    s.SdkPlotNullBars++;
                    continue;
                }
                s.ExcBars++;
                if (s.ExcSamples.Count < 3) s.ExcSamples.Add($"bar {bar}: {ex.GetType().Name}: {ex.Message}");
                var site = SiteOf(ex, stgType);
                s.ExcBySite[site] = s.ExcBySite.GetValueOrDefault(site) + 1;
            }
        }

        private static RunStats RunOne(Type stgType, string mktSymbol, List<SkQuote> quotes, Period period,
            Dictionary<string, object> argOverrides = null, Dictionary<string, object> starveArgs = null)
        {
            var stg = (StgBase)Activator.CreateInstance(stgType);
            var prField = typeof(StgBase).GetField("_pr", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var prList = (List<PlotRecord>)prField.GetValue(stg)!;
            var s = new RunStats { Symbol = mktSymbol, Bars = quotes.Count };
            var pos = new Dictionary<string, (decimal l, decimal sh)>();
            var posPlots = new Dictionary<string, List<(int bar, decimal val, decimal pre, decimal post)>>();
            var prCount = 0;

            var result = BacktestEngine.RunSingleSymbol(stg, mktSymbol, quotes, period, argOverrides, (bar, barTrades, errors) =>
            {
                var p = pos.GetValueOrDefault(mktSymbol);
                var pre = p.l - p.sh;
                ReplayTrades(barTrades, pos, s, bar);
                p = pos.GetValueOrDefault(mktSymbol);
                var post = p.l - p.sh;
                while (prCount < prList.Count)
                {
                    var pr = prList[prCount++];
                    if (!IsPosPlotName(pr.Name)) continue;
                    if (!posPlots.TryGetValue(pr.Name, out var list)) posPlots[pr.Name] = list = new();
                    list.Add((bar, pr.Val, pre, post));
                }
                RecordErrors(errors, s, stgType, bar);
                StarveAfterFirstOpen(stg, s, bar, starveArgs);
            });
            s.Profit = result.TotalProfit;

            // 策略自报持仓 vs 回放真实持仓（同一根内先画后交易 / 先交易后画都算一致）
            foreach (var kv in posPlots)
            {
                if (kv.Value.Count < 5) continue;
                var matches = kv.Value.Count(t => Math.Abs(t.val - t.post) <= 0.0001m || Math.Abs(t.val - t.pre) <= 0.0001m);
                if (matches < 3) continue;
                var bad = kv.Value.Where(t => Math.Abs(t.val - t.post) > 0.0001m && Math.Abs(t.val - t.pre) > 0.0001m).ToList();
                if (bad.Count == 0) continue;
                s.PlotBars += kv.Value.Count;
                s.DesyncBars += bad.Count;
                if (s.FirstDesyncBar < 0) s.FirstDesyncBar = bad[0].bar;
                s.MaxDesync = Math.Max(s.MaxDesync, bad.Max(t => Math.Max(Math.Abs(t.val - t.pre), Math.Abs(t.val - t.post))));
                foreach (var t in bad.Take(2))
                    s.DesyncSamples.Add($"bar {t.bar} [{kv.Key}] 策略自报 {t.val:0.####} / 真实 {t.pre:0.####}→{t.post:0.####}");
            }
            return s;
        }

        private static RunStats RunMulti(Type stgType, string label, Dictionary<string, List<SkQuote>> quotes, Period period,
            Dictionary<string, object> argOverrides = null, Dictionary<string, object> starveArgs = null)
        {
            var stg = (StgBase)Activator.CreateInstance(stgType);
            var s = new RunStats { Symbol = label, Bars = quotes.Values.First().Count };
            var pos = new Dictionary<string, (decimal l, decimal sh)>();
            var result = BacktestEngine.RunMultiSymbol(stg, quotes, argOverrides, (bar, barTrades, errors) =>
            {
                ReplayTrades(barTrades, pos, s, bar);
                RecordErrors(errors, s, stgType, bar);
                StarveAfterFirstOpen(stg, s, bar, starveArgs);
            }, period);
            s.Profit = result.TotalProfit;
            return s;
        }

        // ==================== 单向模式平仓检查 ====================

        /// <summary>策略是否有“0:双向 / 1:仅做多 / 2:仅做空”语义的 mode 参数（网格类的 mode 是 1 做多网格 / 2 做空网格，不算）</summary>
        private static bool HasDirectionMode(Type type)
        {
            var sd = ((StgBase)Activator.CreateInstance(type)).GetStgDesc();
            return sd.ArgDic.ContainsKey("mode") && sd.ArgDescDic.TryGetValue("mode", out var d) && d.Options != null
                   && d.Options.Contains("双向") && d.Options.Contains("仅做多") && d.Options.Contains("仅做空");
        }

        private static Dictionary<string, object> OneWayArgs(int mode)
        {
            return new Dictionary<string, object> { ["mode"] = mode };
        }

        private static string ShortName(string mktSymbol)
        {
            return mktSymbol.Substring(mktSymbol.LastIndexOf('.') + 1);
        }

        /// <summary>一次回放的逐根净持仓（多 - 空），由成交序列回放得到</summary>
        private sealed class PosRun
        {
            public readonly Dictionary<string, decimal[]> Pos = new();
            public int ExcBars;
        }

        private static int TradeSign(OrderType ot)
        {
            return ot == OrderType.BUY || ot == OrderType.BUY_TO_COVER ? 1 : -1;
        }

        private static PosRun RunPositions(Type type, Dictionary<string, List<SkQuote>> quotes, Period period, Dictionary<string, object> args)
        {
            var stg = (StgBase)Activator.CreateInstance(type);
            var isGlobal = ((StgBase)Activator.CreateInstance(type)).GetStgDesc().UseGlobalCalc == 1;
            var deltas = quotes.ToDictionary(kv => kv.Key, kv => new decimal[kv.Value.Count]);
            var run = new PosRun();
            Action<int, List<RemoteTradeRecord>, List<Exception>> onBar = (bar, barTrades, errors) =>
            {
                foreach (var t in barTrades)
                {
                    if (deltas.TryGetValue(t.MktSymbol, out var arr) && bar < arr.Length) arr[bar] += TradeSign(t.OT) * t.Num;
                }
                foreach (var ex in errors)
                {
                    // SDK 测试替身的 Plot 对空值抛异常，是替身特有的假象，不算策略问题
                    if (!(ex.StackTrace ?? "").Contains("StgBase.Plot")) run.ExcBars++;
                }
            };
            if (isGlobal) BacktestEngine.RunMultiSymbol(stg, quotes, args, onBar, period);
            else BacktestEngine.RunSingleSymbol(stg, quotes.Keys.First(), quotes.Values.First(), period, args, onBar);
            foreach (var kv in deltas)
            {
                var pos = new decimal[kv.Value.Length];
                for (int b = 0; b < pos.Length; b++) pos[b] = (b > 0 ? pos[b - 1] : 0m) + kv.Value[b];
                run.Pos[kv.Key] = pos;
            }
            return run;
        }

        /// <summary>把逐根净持仓切成同向持仓段：(开仓bar, 平仓bar)；平仓bar = -1 表示到数据末尾仍然持仓</summary>
        private static List<(int entry, int exit)> Episodes(decimal[] pos, int dir)
        {
            var list = new List<(int, int)>();
            int entry = -1;
            for (int b = 0; b < pos.Length; b++)
            {
                bool holding = dir > 0 ? pos[b] > 0 : pos[b] < 0;
                if (holding && entry < 0) entry = b;
                else if (!holding && entry >= 0)
                {
                    list.Add((entry, b));
                    entry = -1;
                }
            }
            if (entry >= 0) list.Add((entry, -1));
            return list;
        }

        /// <summary>单向持仓段对照双向回放里“同一根开仓”的持仓段，统计平仓时机（tally 各位含义见调用处）</summary>
        private static void CompareEpisodes(decimal[] both, decimal[] one, int dir, int[] tally, List<string> samples, string label)
        {
            var ctrl = new Dictionary<int, int>();
            int maxCtrlHold = 0;
            foreach (var (entry, exit) in Episodes(both, dir))
            {
                ctrl[entry] = exit;
                maxCtrlHold = Math.Max(maxCtrlHold, (exit < 0 ? both.Length : exit) - entry);
            }
            tally[0] += ctrl.Count;
            foreach (var (entry, exit) in Episodes(one, dir))
            {
                tally[1]++;
                if (!ctrl.TryGetValue(entry, out var ctrlExit))
                {
                    // 开仓时机与双向不同，没有“同一根开仓”的对照。这种持仓段到数据末尾仍然拿着、
                    // 持有时间比双向模式任何一段都长 60 根以上、其间双向模式还完成过一轮同向平仓，
                    // 说明单向模式很可能把该平的仓一直拿着没平
                    tally[6]++;
                    int hold = one.Length - entry;
                    if (exit < 0 && hold >= maxCtrlHold + 60 && ctrl.Any(kv => kv.Value >= entry && kv.Value < both.Length))
                    {
                        tally[7]++;
                        if (samples.Count < 4)
                            samples.Add($"{label} bar {entry} 开仓，到数据末尾(bar {one.Length - 1})仍未平仓，已持有 {hold} 根；双向模式最长一段只持有 {maxCtrlHold} 根");
                    }
                    continue;
                }
                tally[2]++;
                if (exit == ctrlExit) tally[3]++;
                else if (ctrlExit < 0 || (exit >= 0 && exit < ctrlExit)) tally[4]++;
                else
                {
                    tally[5]++;
                    if (samples.Count < 4)
                        samples.Add($"{label} bar {entry} 开仓，双向模式 bar {ctrlExit} 已平仓，单向模式{(exit < 0 ? "到数据末尾仍未平仓" : "到 bar " + exit + " 才平仓")}");
                }
            }
        }

        private void PrintStrategy(string name, bool isGlobal, RunStats[] stats, List<string> failures, Period period)
        {
            var sum = new
            {
                Runs = stats.Length,
                Trades = stats.Sum(x => x.Trades),
                BadLot = stats.Sum(x => x.BadLot),
                CoverExceeds = stats.Sum(x => x.CoverExceeds),
                HedgeLock = stats.Sum(x => x.HedgeLock),
                Desync = stats.Where(x => x.DesyncBars > 0).ToList(),
                Exc = stats.Where(x => x.ExcBars > 0).ToList(),
                NoTrade = stats.Count(x => x.Trades == 0),
                Profitable = stats.Count(x => x.Profit > 0),
                SdkPlotNull = stats.Sum(x => x.SdkPlotNullBars),
            };
            var firstBars = stats.Where(x => x.FirstTradeBar >= 0).Select(x => x.FirstTradeBar).OrderBy(v => v).ToList();
            var firstMedian = firstBars.Count == 0 ? -1 : firstBars[firstBars.Count / 2];

            _output.WriteLine("");
            _output.WriteLine($"[{name}]{(isGlobal ? " (多品种)" : "")}{(period == Period.TIME_15M ? " (15分钟)" : "")}  品种数:{sum.Runs}  成交:{sum.Trades}  零成交品种:{sum.NoTrade}  " +
                              $"盈利品种:{sum.Profitable}  首次成交中位bar:{firstMedian}" +
                              (sum.SdkPlotNull > 0 ? $"  SDK绘图空值bar:{sum.SdkPlotNull}" : ""));
            if (sum.NoTrade > 0 && !isGlobal)
                _output.WriteLine($"    零成交品种: {string.Join(", ", stats.Where(x => x.Trades == 0).Select(x => x.Symbol.Substring(x.Symbol.LastIndexOf('.') + 1)))}");

            var bad = new List<string>();
            if (sum.BadLot > 0)
            {
                bad.Add($"手数不合规 {sum.BadLot} 笔 / {stats.Count(x => x.BadLot > 0)} 品种");
                foreach (var x in stats.Where(x => x.BadLot > 0).Take(4))
                {
                    _output.WriteLine($"    ✗ 手数不合规 {x.Symbol}: {x.BadLot} 笔  {x.LotSamples.FirstOrDefault()}");
                }
            }
            if (sum.CoverExceeds > 0)
            {
                bad.Add($"平仓超持仓 {sum.CoverExceeds} 笔 / {stats.Count(x => x.CoverExceeds > 0)} 品种");
                foreach (var x in stats.Where(x => x.CoverExceeds > 0).Take(3)) _output.WriteLine($"    ✗ 平仓超持仓 {x.Symbol}: {x.CoverExceeds} 笔");
            }
            if (sum.Desync.Count > 0)
            {
                bad.Add($"漏仓(自报持仓≠真实持仓) {sum.Desync.Count}/{sum.Runs} 品种, 最多差 {sum.Desync.Max(x => x.MaxDesync):0.####}");
                foreach (var x in sum.Desync.Take(3))
                {
                    _output.WriteLine($"    ✗ 漏仓 {x.Symbol}: {x.DesyncBars}/{x.PlotBars} 根不一致, 首根 bar {x.FirstDesyncBar}");
                    foreach (var d in x.DesyncSamples.Take(2)) _output.WriteLine($"        {d}");
                }
            }
            if (sum.Exc.Count > 0)
            {
                bad.Add($"逐根异常 {sum.Exc.Sum(x => x.ExcBars)} 根 / {sum.Exc.Count} 品种");
                foreach (var g in sum.Exc.SelectMany(x => x.ExcBySite).GroupBy(kv => kv.Key).OrderByDescending(g => g.Sum(kv => kv.Value)).Take(4))
                    _output.WriteLine($"    ✗ 异常 @ {g.Key}: {g.Sum(kv => kv.Value)} 根");
                foreach (var d in sum.Exc.First().ExcSamples.Take(2)) _output.WriteLine($"        {d}");
            }
            if (sum.HedgeLock > 0)
            {
                _output.WriteLine($"    ⚠ 多空对锁 {sum.HedgeLock} 笔 / {stats.Count(x => x.HedgeLock > 0)} 品种");
                foreach (var x in stats.Where(x => x.HedgeLock > 0).Take(3)) _output.WriteLine($"        ⚠ 对锁 {x.Symbol}: {x.HedgeLock} 笔");
            }

            foreach (var b in bad) failures.Add($"{name}: {b}");
        }
    }
}
