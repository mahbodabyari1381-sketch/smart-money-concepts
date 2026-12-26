// =================================================================================================
// Golden FVG (M8) Automated Trading Strategy for cTrader Automate (cAlgo.API)
// C8-seeded implementation with configurable range validity and NY DST handling, configurable R cancellation,
// money management, chart drawings, CSV logging and restart state recovery.
// =================================================================================================
// RANGE ZONES:
// By default every qualified three-candle FVG triplet from Range Calculation Start through
// the bot end time produces a valid range (Low..High of C2 on the Range Timeframe).
// Optional LastRangeBeforeBotStart mode keeps only the newest range whose C3 closed no
// later than NY Start. The selected range remains valid until bot end; RangeZoneExtendBars
// controls only chart display length. Progression uses CloseBeyondPrevHigh or HighStairStep.
//
// C8:
// The first valid three-candle FVG opposite the selected range direction. At least one
// C8 candle must be completely outside a valid range and a different candle must touch
// that range. Break Level is asymmetric: bullish C8 => Low(C1), bearish C8 => High(C3).
// Only the break-level line is drawn (green for bullish C8, light red for bearish C8).
//
// M8:
// The first three-candle FVG in the selected range direction, opposite C8. The C8 break
// level must be inside the M8 gap, and no M8 candle body/open/close/shadow may cross it.
// The limit order is independently selectable at GapStart or GapEnd (default GapEnd).
//
// Removed completely from active strategy logic: M7 detection and M7-dependent rules,
// close rules, mandatory in-range gate, liquidity sweeps/levels and C8 timing relative
// to M7. Legacy identifiers are retained only where needed to read old saved state.
// =================================================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using cAlgo.API;
using cAlgo.API.Internals;

namespace cAlgo.Robots
{
    public enum AllowedTimeframe
    {
        M1,
        M3,
        M5,
        M15,
        M30,
        H1
    }

    // Limit order can be placed at either edge of the confirmed golden FVG gap.
    // GapEnd preserves the original ProximalCandle3 behaviour and is the default.
    public enum GoldenLimitPlacement
    {
        GapStart,
        GapEnd
    }

    public enum RiskBasis
    {
        Equity,
        Balance
    }

    public enum RiskSizingMode
    {
        Percent,
        FixedUsd
    }

    public enum RiskRewardOption
    {
        RR_1_1,
        RR_1_1_5,
        RR_1_2,
        RR_1_2_5,
        RR_1_3,
        RR_1_4,
        Custom
    }

    // RANGE ZONE (new): selectable timeframe for detecting the RANGE zone (separate Bars series).
    public enum RangeZoneTimeframe
    {
        M5,
        M15,
        M30,
        H1,
        H4
    }

    // RANGE ZONE progression basis. Default (user-confirmed) = CloseBeyondPrevHigh:
    // every Close beyond previous candle High (bullish) / below previous candle Low (bearish).
    public enum RangeProgressionBasis
    {
        CloseBeyondPrevHigh,
        HighStairStep
    }

    // Controls which qualified ranges are valid for C8/M8 selection.
    public enum RangeZoneValidityMode
    {
        AllQualifiedRanges,
        LastRangeBeforeBotStart
    }

    // Legacy state names are retained for numeric LocalStorage compatibility.
    // Revised setups use C8Formed and the normal order/position states only.
    public enum SetupState
    {
        WaitingForM7,
        M7Detected,
        WaitingForLiquiditySweep,
        M7Invalidated,
        LiquiditySwept,
        WaitingForGoldenFVG,
        GoldenFVGConfirmed,
        PendingOrderPlaced,
        PendingOrderReplaced,
        PendingOrderCancelledAt1R,
        PositionOpened,
        SetupCompleted,
        SetupExpired,
        WaitingForC8,
        C8Formed
    }

    public sealed class GoldenFvgInfo
    {
        public int SequenceNumber { get; set; }
        public DateTime C1OpenTimeUtc { get; set; }
        public DateTime C2OpenTimeUtc { get; set; }
        public DateTime C3OpenTimeUtc { get; set; }
        public DateTime ConfirmCandleOpenTimeUtc { get; set; }
        public int ConfirmCandlePositionInFvg { get; set; } // 1, 2, or 3
        public double GapLow { get; set; }
        public double GapHigh { get; set; }
        public double EntryPrice { get; set; }
        public double StopLossPrice { get; set; }
        public double TakeProfitPrice { get; set; }
        public double OneRPrice { get; set; }
        public double RiskRewardRatio { get; set; }
    }

    // One qualified range zone. RangeLow/RangeHigh are the Low/High of its C2 candle
    // on the Range timeframe; all qualified zones for a date are retained.
    public sealed class RangeZoneInfo
    {
        public DateTime TradingDateNy { get; set; }
        public DateTime SessionStartUtc { get; set; }
        public bool Bullish { get; set; }
        public DateTime C1OpenTimeUtc { get; set; }
        public DateTime C2OpenTimeUtc { get; set; }
        public DateTime C3OpenTimeUtc { get; set; }
        public double GapLow { get; set; }
        public double GapHigh { get; set; }
        public double RangeLow { get; set; }    // Low of C2 (middle candle) of the defining gap
        public double RangeHigh { get; set; }   // High of C2 (middle candle) of the defining gap
        public bool ProgHigh { get; set; }
        public bool ProgClose { get; set; }
        public int TimeframeMinutes { get; set; }
        public int StartHourNy { get; set; }
        public int StartMinuteNy { get; set; }
    }

    // The class name is retained for saved-state/broker compatibility. Revised
    // setups are seeded by C8; legacy M7 fields below are serialization-only.
    public sealed class M7Setup
    {
        public int Id { get; set; }
        public DateTime TradingDateNy { get; set; }
        public TradeType Direction { get; set; }
        public SetupState State { get; set; }

        public DateTime M7FormationTimeUtc { get; set; } // C3 close/confirmation approx or C3 open
        public DateTime M7C1OpenTimeUtc { get; set; }
        public DateTime M7C2OpenTimeUtc { get; set; }
        public DateTime M7C3OpenTimeUtc { get; set; }
        public double M7GapLow { get; set; }
        public double M7GapHigh { get; set; }
        public double M7C3High { get; set; }
        public double M7C3Low { get; set; }
        public double LiquidityLevel { get; set; }
        public double M7C1High { get; set; }
        public double M7C1Low { get; set; }

        public bool LiquiditySwept { get; set; }
        public DateTime? SweepTimeUtc { get; set; }
        public DateTime? SweepBarOpenTimeUtc { get; set; }
        public double SweepExtremePrice { get; set; }

        // ===== C8 condition (revised) =====
        // C8 is the first valid three-candle FVG opposite the selected range direction.
        // Break level: bullish C8 => Low(C1); bearish C8 => High(C3).
        // M8 must form afterward, with that break level inside its gap and no candle crossing it.
        public bool C8Found { get; set; }
        public DateTime? C8C1OpenTimeUtc { get; set; }
        public DateTime? C8C3OpenTimeUtc { get; set; }
        public double C8GapLow { get; set; }
        public double C8GapHigh { get; set; }
        public double C8BreakLevel { get; set; }

        // Identity of the range selected when C8 was confirmed. This keeps multiple
        // simultaneous range zones deterministic across restarts.
        public DateTime? SelectedRangeC1OpenTimeUtc { get; set; }
        public bool SelectedRangeBullish { get; set; }

        public List<GoldenFvgInfo> GoldenFvgs { get; set; } = new List<GoldenFvgInfo>();
        public GoldenFvgInfo LastGoldenFvg { get; set; }

        public double VolumeUnits { get; set; }
        public long PendingOrderId { get; set; }
        public long PositionId { get; set; }
        public string OrderComment { get; set; }
        public string OrderStatus { get; set; } = "None";
        public string TradeResult { get; set; } = "None";
        public string InvalidationReason { get; set; } = string.Empty;
        public bool CsvRecorded { get; set; }

        // In-memory guard against queueing the same final row more than once.
        // CsvRecorded is set only after the row has actually been appended.
        public bool CsvQueued { get; set; }

        public DateTime LastCancelAttemptUtc { get; set; } = DateTime.MinValue;
        public int ConsecutiveCancelFailures { get; set; }

        public List<string> DrawnObjectNames { get; set; } = new List<string>();
    }

    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class M7GoldenFVGcBot : Robot
    {
        #region Parameters - General

        [Parameter("Trading Symbol (Blank = Chart)", Group = "General", DefaultValue = "")]
        public string TradingSymbolName { get; set; }

        [Parameter("Trading Timeframe", Group = "General", DefaultValue = AllowedTimeframe.M5)]
        public AllowedTimeframe TradingTimeframe { get; set; }

        [Parameter("Magic Number", Group = "General", DefaultValue = 7008, MinValue = 1)]
        public int MagicNumber { get; set; }

        [Parameter("Bot Label", Group = "General", DefaultValue = "M7_GoldenFVG")]
        public string BotLabel { get; set; }

        #endregion

        #region Parameters - Time (New York)

        [Parameter("New York Start Hour", Group = "New York Time", DefaultValue = 9, MinValue = 0, MaxValue = 23)]
        public int NewYorkStartHour { get; set; }

        [Parameter("New York Start Minute", Group = "New York Time", DefaultValue = 30, MinValue = 0, MaxValue = 59)]
        public int NewYorkStartMinute { get; set; }

        [Parameter("Enable Trading End Time", Group = "New York Time", DefaultValue = true)]
        public bool EnableTradingEndTime { get; set; }

        [Parameter("New York End Hour", Group = "New York Time", DefaultValue = 17, MinValue = 0, MaxValue = 23)]
        public int NewYorkEndHour { get; set; }

        [Parameter("New York End Minute", Group = "New York Time", DefaultValue = 0, MinValue = 0, MaxValue = 59)]
        public int NewYorkEndMinute { get; set; }

        [Parameter("Enable Close All Account Trades", Group = "New York Time", DefaultValue = true)]
        public bool EnableCloseAllAtNewYorkTime { get; set; }

        [Parameter("Close All Account Trades Hour (NY)", Group = "New York Time", DefaultValue = 17, MinValue = 0, MaxValue = 23)]
        public int CloseAllNewYorkHour { get; set; }

        [Parameter("Close All Account Trades Minute (NY)", Group = "New York Time", DefaultValue = 0, MinValue = 0, MaxValue = 59)]
        public int CloseAllNewYorkMinute { get; set; }

        #endregion

        #region Parameters - Strategy Rules

        [Parameter("Golden FVG Limit Placement", Group = "Strategy", DefaultValue = GoldenLimitPlacement.GapEnd)]
        public GoldenLimitPlacement LimitPlacement { get; set; }


        #endregion

        #region Parameters - Range Zone (New - replaces Pre-Start Range)

        // AllQualifiedRanges (default) keeps every qualified C2 Low..High range valid
        // until bot end and uses the oldest compatible touched range for C8/M8.
        // LastRangeBeforeBotStart keeps only the newest range completed by NY Start.
        // RangeZoneExtendBars controls only chart length, never range validity.
        [Parameter("Enable Range Zone Filter", Group = "Range Zone (New)", DefaultValue = true)]
        public bool EnableRangeZoneFilter { get; set; }

        // Default preserves the existing all-qualified-ranges behavior. The optional
        // last-before-start mode uses one range, completed no later than NY Start.
        [Parameter("Range Zone Validity Mode", Group = "Range Zone (New)", DefaultValue = RangeZoneValidityMode.AllQualifiedRanges)]
        public RangeZoneValidityMode RangeValidityMode { get; set; }


        [Parameter("Range Calculation Start Hour (NY)", Group = "Range Zone (New)", DefaultValue = 9, MinValue = 0, MaxValue = 23)]
        public int RangeCalculationStartHourNy { get; set; }

        [Parameter("Range Calculation Start Minute (NY)", Group = "Range Zone (New)", DefaultValue = 30, MinValue = 0, MaxValue = 59)]
        public int RangeCalculationStartMinuteNy { get; set; }

        [Parameter("Range Timeframe (M5/M15/M30/H1/H4)", Group = "Range Zone (New)", DefaultValue = RangeZoneTimeframe.M5)]
        public RangeZoneTimeframe RangeTimeframe { get; set; }

        [Parameter("Range Progression Basis", Group = "Range Zone (New)", DefaultValue = RangeProgressionBasis.CloseBeyondPrevHigh)]
        public RangeProgressionBasis RangeZoneProgressionBasis { get; set; }

        [Parameter("Range Zone Box Length (bars)", Group = "Range Zone (New)", DefaultValue = 40, MinValue = 1, MaxValue = 1000)]
        public int RangeZoneExtendBars { get; set; }

        #endregion

        #region Parameters - Money Management

        [Parameter("Risk Sizing Mode", Group = "Money Management", DefaultValue = RiskSizingMode.Percent)]
        public RiskSizingMode RiskSizing { get; set; }

        [Parameter("Fixed Risk (USD)", Group = "Money Management", DefaultValue = 10.0, MinValue = 0.01, Step = 1.0)]
        public double FixedRiskUsd { get; set; }

        [Parameter("Risk Percent (%)", Group = "Money Management", DefaultValue = 1.0, MinValue = 0.01, MaxValue = 100.0, Step = 0.1)]
        public double RiskPercent { get; set; }

        [Parameter("Risk Based On", Group = "Money Management", DefaultValue = RiskBasis.Equity)]
        public RiskBasis RiskBasedOn { get; set; }

        [Parameter("Risk Reward Preset", Group = "Money Management", DefaultValue = RiskRewardOption.RR_1_1)]
        public RiskRewardOption RiskRewardPreset { get; set; }

        [Parameter("Custom Risk Reward (1:X)", Group = "Money Management", DefaultValue = 1.0, MinValue = 0.1, MaxValue = 100.0, Step = 0.1)]
        public double CustomRiskReward { get; set; }

        [Parameter("Maximum Daily Trades", Group = "Money Management", DefaultValue = 1, MinValue = 1, MaxValue = 100)]
        public int MaximumDailyTrades { get; set; }

        #endregion

        #region Parameters - Execution & Output

        // Spread adjustment in symbol pips: zero preserves the original stop.
        [Parameter("Manual Spread for SL (Pips)", Group = "Execution", DefaultValue = 0.0, MinValue = 0.0, Step = 0.1)]
        public double ManualSpreadForSl { get; set; }

        [Parameter("Cancel Limit At R", Group = "Execution", DefaultValue = 1.0, MinValue = 0.1, MaxValue = 10.0, Step = 0.1)]
        public double CancelLimitAtR { get; set; }

        [Parameter("Enable Buy", Group = "Execution", DefaultValue = true)]
        public bool EnableBuy { get; set; }

        [Parameter("Enable Sell", Group = "Execution", DefaultValue = true)]
        public bool EnableSell { get; set; }

        [Parameter("Enable Chart Drawings", Group = "Execution", DefaultValue = true)]
        public bool EnableChartDrawings { get; set; }

        [Parameter("Enable Detailed Logs", Group = "Execution", DefaultValue = true)]
        public bool EnableDetailedLogs { get; set; }

        [Parameter("Enable CSV Export", Group = "Execution", DefaultValue = true)]
        public bool EnableCsvExport { get; set; }

        [Parameter("CSV File Path (Blank = Default)", Group = "Execution", DefaultValue = "")]
        public string CsvFilePath { get; set; }

        #endregion

        #region Private Fields

        private Symbol _symbol;
        private Bars _bars;
        private TimeFrame _selectedTimeFrame;
        private int _tfMinutes;
        private TimeZoneInfo _nyTimeZone;

        private string _effectiveLabel;
        private string _storageKey;
        private string _legacyStorageKey;
        private string _resolvedCsvPath;
        private bool _csvDisabledDueToError;
        private string _lastSavedStatePayload;
        private sealed class PendingCsvRow
        {
            public string Line { get; set; }
            public M7Setup Setup { get; set; }
        }

        private static readonly object CsvFileSync = new object();
        private readonly List<PendingCsvRow> _pendingCsvRows = new List<PendingCsvRow>();

        private readonly List<M7Setup> _setups = new List<M7Setup>();
        private readonly HashSet<long> _countedPositionIdsToday = new HashSet<long>();
        private readonly HashSet<string> _detectedC8Keys = new HashSet<string>();
        private readonly HashSet<long> _selfCancelOrderIds = new HashSet<long>();
        private readonly HashSet<long> _positionsRequiringProtection = new HashSet<long>();
        private readonly HashSet<long> _orphanPendingOrderIds = new HashSet<long>();
        private Bars _rangeBars;
        private TimeFrame _rangeTimeFrame;
        private int _rangeTfMinutes = 5;
        private bool _subscribedRangeBarOpened;
        private readonly Dictionary<DateTime, List<RangeZoneInfo>> _rangeZonesByDate = new Dictionary<DateTime, List<RangeZoneInfo>>();
        private readonly HashSet<DateTime> _loggedRangeZoneDates = new HashSet<DateTime>();
        private readonly HashSet<DateTime> _loggedMissingRangeZoneDates = new HashSet<DateTime>();
        private readonly HashSet<string> _rangeZoneDrawnKeys = new HashSet<string>();

        private DateTime _currentTradingDateNy = DateTime.MinValue;
        private DateTime _lastProcessedBarOpenTimeUtc = DateTime.MinValue;
        private DateTime _lastEodCleanupRetryUtc = DateTime.MinValue;
        private DateTime _lastProtectionRetryUtc = DateTime.MinValue;
        private DateTime _lastOrphanCancelRetryUtc = DateTime.MinValue;
        private DateTime _lastCsvRetryUtc = DateTime.MinValue;
        private DateTime _closeAllCompletedNyDate = DateTime.MinValue;
        private DateTime _lastCloseAllRetryUtc = DateTime.MinValue;
        private DateTime _closeAllCleanSinceUtc = DateTime.MinValue;
        private bool _isClosingAllAccountTrades;
        private int _nextSetupId = 1;
        private int _dailyTradesCount;
        private bool _endOfDayCleaned;
        private bool _tradingHaltedForDay;
        private bool _differentSymbolChartWarningLogged;
        private bool _isProcessingTickOrBar;
        private bool _isProcessingClosedBars;
        private bool _subscribedTargetSymbolTick;
        private bool _subscribedTargetBarOpened;
        private bool _isOperational;
        private bool _isStopping;
        private bool _isCancellingAllBotOrders;

        #endregion

        #region cTrader Lifecycle

        protected override void OnStart()
        {
            _isOperational = false;
            _isStopping = false;

            try
            {
                _nyTimeZone = ResolveNewYorkTimeZone();

                string requestedSymbol = string.IsNullOrWhiteSpace(TradingSymbolName)
                    ? Symbol.Name
                    : TradingSymbolName.Trim();

                _symbol = requestedSymbol.Equals(Symbol.Name, StringComparison.OrdinalIgnoreCase)
                    ? Symbol
                    : Symbols.GetSymbol(requestedSymbol);

                if (_symbol == null)
                {
                    Print("ERROR: Trading symbol '{0}' not found on broker. Stopping cBot.", requestedSymbol);
                    Stop();
                    return;
                }

                _selectedTimeFrame = MapTimeFrame(TradingTimeframe, out _tfMinutes);
                _bars = (_symbol.Name.Equals(Symbol.Name, StringComparison.OrdinalIgnoreCase) && _selectedTimeFrame == TimeFrame)
                    ? Bars
                    : MarketData.GetBars(_selectedTimeFrame, _symbol.Name);

                if (_bars == null)
                {
                    Print("ERROR: Unable to load market bars for {0} {1}. Stopping cBot.", _symbol.Name, TradingTimeframe);
                    Stop();
                    return;
                }

                // Range Zone: separate Bars series for the adjustable Range timeframe (M5/M15/M30/H1/H4).
                // Defaults to the Trading bars when the timeframes match.
                _rangeTimeFrame = MapRangeZoneTimeFrame(RangeTimeframe, out _rangeTfMinutes);
                if (EnableRangeZoneFilter)
                {
                    _rangeBars = (_rangeTimeFrame == _selectedTimeFrame)
                        ? _bars
                        : MarketData.GetBars(_rangeTimeFrame, _symbol.Name);
                    if (_rangeBars == null)
                    {
                        Print("WARNING: Range Zone bars ({0}) unavailable for {1}; falling back to Trading bars {2} .", RangeTimeframe, _symbol.Name, TradingTimeframe);
                        _rangeBars = _bars;
                        _rangeTfMinutes = _tfMinutes;
                    }
                    else if (!object.ReferenceEquals(_rangeBars, _bars) && RunningMode == RunningMode.RealTime)
                    {
                        try
                        {
                            int rangeHistoryAttempts = 0;
                            while (_rangeBars.Count < 50 && rangeHistoryAttempts < 5)
                            {
                                if (_rangeBars.LoadMoreHistory() <= 0)
                                    break;
                                rangeHistoryAttempts++;
                            }
                        }
                        catch (Exception ex)
                        {
                            if (EnableDetailedLogs)
                                Print("Range Zone history preload warning (continuing): {0}", ex.Message);
                        }
                    }
                }
                else
                {
                    _rangeBars = _bars;
                    _rangeTfMinutes = _tfMinutes;
                }

                // LoadMoreHistory is only meaningful in RealTime; in Backtesting it can fail or stall cTrader
                if (RunningMode == RunningMode.RealTime)
                {
                    try
                    {
                        int historyAttempts = 0;
                        while (_bars.Count < 50 && historyAttempts < 5)
                        {
                            if (_bars.LoadMoreHistory() <= 0)
                                break;
                            historyAttempts++;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (EnableDetailedLogs)
                            Print("History preload warning (continuing): {0}", ex.Message);
                    }
                }

                string cleanLabel = string.IsNullOrWhiteSpace(BotLabel) ? "M7_GoldenFVG" : BotLabel.Trim();
                _effectiveLabel = string.Format(CultureInfo.InvariantCulture, "{0}_{1}", cleanLabel, MagicNumber);
                _storageKey = BuildStorageKey(_symbol.Name, _effectiveLabel);
                _legacyStorageKey = BuildLegacyStorageKey(_symbol.Name, _effectiveLabel);
                _resolvedCsvPath = ResolveCsvPath();

                if (EnableCloseAllAtNewYorkTime)
                {
                    Print("WARNING: Close-all-account schedule is ENABLED. At {0:00}:{1:00} New York time, ALL account positions and pending orders will be closed/cancelled. New entries by this robot are blocked afterward.",
                        Math.Max(0, Math.Min(23, CloseAllNewYorkHour)),
                        Math.Max(0, Math.Min(59, CloseAllNewYorkMinute)));
                }

                PendingOrders.Filled += OnPendingOrdersFilled;
                PendingOrders.Cancelled += OnPendingOrdersCancelled;
                Positions.Opened += OnPositionsOpened;
                Positions.Closed += OnPositionsClosed;

                if (!_symbol.Name.Equals(Symbol.Name, StringComparison.OrdinalIgnoreCase))
                {
                    _symbol.Tick += OnTargetSymbolTick;
                    _subscribedTargetSymbolTick = true;
                }

                if (_bars != Bars)
                {
                    _bars.BarOpened += OnTargetBarOpened;
                    _subscribedTargetBarOpened = true;
                }

                if (EnableRangeZoneFilter && _rangeBars != null &&
                    !object.ReferenceEquals(_rangeBars, _bars) &&
                    !object.ReferenceEquals(_rangeBars, Bars))
                {
                    _rangeBars.BarOpened += OnTargetBarOpened;
                    _subscribedRangeBarOpened = true;
                }

                DateTime nowUtc = NormalizeUtc(Server.TimeInUtc);
                DateTime nowNy = ConvertUtcToNy(nowUtc);
                DateTime currentSessionDateNy = GetTradingSessionDateNy(nowNy);

                PreloadHistoryForRangeZone(currentSessionDateNy, nowUtc);

                bool restored = RunningMode == RunningMode.RealTime && RestoreStateFromLocalStorage(currentSessionDateNy);

                if (!restored)
                {
                    _currentTradingDateNy = currentSessionDateNy;
                    _dailyTradesCount = CountBrokerTradesForNyDate(_currentTradingDateNy);
                    _lastProcessedBarOpenTimeUtc = _bars.Count >= 2
                        ? NormalizeUtc(_bars.OpenTimes[_bars.Count - 2])
                        : DateTime.MinValue;
                    _endOfDayCleaned = false;
                    if (_closeAllCompletedNyDate.Ticks == 0 || _closeAllCompletedNyDate.Date != currentSessionDateNy)
                        _closeAllCompletedNyDate = DateTime.MinValue;
                    _tradingHaltedForDay = IsCloseAllBlockingTrading(nowNy);
                }
                else
                {
                    try
                    {
                        ReconcileBrokerStateOnStart(currentSessionDateNy);
                        RetryCsvPersistence(nowUtc);
                    }
                    catch (Exception ex)
                    {
                        Print("FATAL broker reconciliation error on start: {0}. Cancelling bot pending orders and stopping.", ex);
                        try { CancelAllBotPendingOrders("StartupReconciliationFailed", SetupState.SetupExpired); } catch { }
                        _isOperational = false;
                        try { Stop(); } catch { }
                        return;
                    }

                    RemoveLegacyRangePatternDrawings();
                    RedrawActiveVisualsOnStart();
                }

                if (EnableDetailedLogs)
                {
                    TimeSpan startTodLog = GetStartTimeOfDay();
                    TimeSpan endTodLog = GetEndTimeOfDay();
                    TimeSpan rangeStartTodLog = GetRangeStartTimeOfDay();
                    string rangeZoneLog = EnableRangeZoneFilter
                        ? string.Format(CultureInfo.InvariantCulture, "ON TF={0} Basis={1} RangeStart={2:00}:{3:00} Mode={4}", RangeTimeframe, RangeZoneProgressionBasis, rangeStartTodLog.Hours, rangeStartTodLog.Minutes, RangeValidityMode)
                        : "OFF";
                    Print("GoldenFVG Started | Symbol={0} | TF={1} | Label={2} | LimitPlacement={3} | CancelAtR={4:0.##} | RR={5:0.##} | Risk={6} | NY Window={7:00}:{8:00} - {9} | RangeZone={10} | Restored={11}",
                        _symbol.Name,
                        TradingTimeframe,
                        _effectiveLabel,
                        LimitPlacement,
                        GetCancelLimitAtR(),
                        GetRiskRewardRatio(),
                        RiskSizing == RiskSizingMode.FixedUsd
                            ? string.Format(CultureInfo.InvariantCulture, "{0:0.##} USD fixed", FixedRiskUsd)
                            : string.Format(CultureInfo.InvariantCulture, "{0:0.##}% ({1})", RiskPercent, RiskBasedOn),
                        startTodLog.Hours,
                        startTodLog.Minutes,
                        EnableTradingEndTime ? string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", endTodLog.Hours, endTodLog.Minutes) : "Disabled",
                        rangeZoneLog,
                        restored);
                }

                if (EnableRangeZoneFilter)
                {
                    Print("RANGE ZONES active | RangeTF={0} | Basis={1} | RangeStart={2:00}:{3:00} | Mode={4} | Valid ranges remain valid until bot end | C8 must touch outside+inside; direction=oldest touched compatible range in AllQualifiedRanges mode; M7/close/in-range/liquidity rules removed",
                        RangeTimeframe, RangeZoneProgressionBasis, GetRangeStartTimeOfDay().Hours, GetRangeStartTimeOfDay().Minutes, RangeValidityMode);
                }

                AuditOrphanBrokerOrdersOnStart();
                AuditOrphanBrokerPositionsOnStart();
                CheckCloseAllAtNewYorkTime(nowUtc, nowNy);

                if (restored)
                {
                    // Migrate restored state to the collision-resistant, persistent key.
                    SaveStateToLocalStorage(flushNow: true);
                    ProcessClosedBars();
                }

                _isOperational = true;
            }
            catch (Exception ex)
            {
                _isOperational = false;
                Print("FATAL OnStart error (cBot stopped to avoid trading in an invalid state): {0}", ex);
                try { Stop(); } catch { }
            }
        }

        protected override void OnTick()
        {
            if (_isOperational && !_isStopping && _symbol != null && _symbol.Name.Equals(Symbol.Name, StringComparison.OrdinalIgnoreCase))
                HandleMarketTick();
            else if (_isOperational && !_isStopping)
                RunCloseAllSchedule();
        }

        private void OnTargetSymbolTick(SymbolTickEventArgs args)
        {
            if (_isOperational && !_isStopping && _symbol != null)
                HandleMarketTick();
            else if (_isOperational && !_isStopping)
                RunCloseAllSchedule();
        }

        private void RunCloseAllSchedule()
        {
            // Keep the account-wide schedule active even when this cBot is attached to
            // another symbol and its target symbol has no tick.
            if (_isProcessingTickOrBar || _symbol == null)
                return;

            _isProcessingTickOrBar = true;
            try
            {
                DateTime nowUtc = NormalizeUtc(Server.TimeInUtc);
                DateTime nowNy = ConvertUtcToNy(nowUtc);
                EnsureCurrentTradingDay(nowNy);
                CheckCloseAllAtNewYorkTime(nowUtc, nowNy);
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("Close-all schedule warning: {0}", ex.Message);
            }
            finally
            {
                _isProcessingTickOrBar = false;
            }
        }

        protected override void OnBar()
        {
            if (_isOperational && !_isStopping && _bars == Bars)
                HandleMarketBar();
            else if (_isOperational && !_isStopping)
                RunCloseAllSchedule();
        }

        private void OnTargetBarOpened(BarOpenedEventArgs args)
        {
            if (_isOperational && !_isStopping && _bars != null)
                HandleMarketBar();
            else if (_isOperational && !_isStopping)
                RunCloseAllSchedule();
        }

        private void HandleMarketBar()
        {
            if (_isProcessingTickOrBar || _isProcessingClosedBars)
                return;

            _isProcessingTickOrBar = true;
            try
            {
                ProcessClosedBars();
            }
            finally
            {
                _isProcessingTickOrBar = false;
            }
        }

        protected override void OnException(Exception exception)
        {
            Print("Unhandled exception captured (Operational={0}): {1}", _isOperational, exception != null ? exception.ToString() : "Unknown");
        }

        protected override void OnError(Error error)
        {
            if (EnableDetailedLogs && error != null)
                Print("Broker trade error captured (cBot remains active): {0}", error.Code);
        }

        protected override void OnStop()
        {
            _isStopping = true;
            _isOperational = false;

            try
            {
                PendingOrders.Filled -= OnPendingOrdersFilled;
                PendingOrders.Cancelled -= OnPendingOrdersCancelled;
                Positions.Opened -= OnPositionsOpened;
                Positions.Closed -= OnPositionsClosed;

                if (_subscribedTargetSymbolTick && _symbol != null)
                {
                    _symbol.Tick -= OnTargetSymbolTick;
                    _subscribedTargetSymbolTick = false;
                }

                if (_subscribedTargetBarOpened && _bars != null)
                {
                    _bars.BarOpened -= OnTargetBarOpened;
                    _subscribedTargetBarOpened = false;
                }

                if (_subscribedRangeBarOpened && _rangeBars != null)
                {
                    _rangeBars.BarOpened -= OnTargetBarOpened;
                    _subscribedRangeBarOpened = false;
                }

                // Persist CSV rows before saving CsvRecorded flags.
                FlushPendingCsvRows();

                if (RunningMode == RunningMode.RealTime && _symbol != null && !string.IsNullOrWhiteSpace(_storageKey))
                    SaveStateToLocalStorage(flushNow: true);
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("OnStop warning: {0}", ex.Message);
            }
        }

        #endregion

        #region Tick & Bar Processing Engine

        private void HandleMarketTick()
        {
            if (_isProcessingTickOrBar || _symbol == null || _bars == null)
                return;

            _isProcessingTickOrBar = true;
            try
            {
                DateTime nowUtc = NormalizeUtc(Server.TimeInUtc);
                DateTime nowNy = ConvertUtcToNy(nowUtc);

                EnsureCurrentTradingDay(nowNy);
                if (CheckCloseAllAtNewYorkTime(nowUtc, nowNy))
                    return;

                RetryPositionProtectionGuards(nowUtc);
                RetryOrphanPendingOrderCancellation(nowUtc);

                // Section 12: configured-R cancellation must be checked even while candles are still forming (tick-level)
                EvaluateConfigurableRCancellations(nowUtc);

                // Section 15: Check Trading End Time on tick as well
                CheckTradingEndTime(nowUtc, nowNy);

                // Ensure closed bars for target TF are processed promptly even if chart TF != TradingTimeframe
                ProcessClosedBars();

                // CSV I/O is deliberately last so it can never delay time-critical configured-R or EOD cancellation.
                RetryCsvPersistence(nowUtc);
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("Tick processing warning (cBot remains active): {0}", ex.Message);
            }
            finally
            {
                _isProcessingTickOrBar = false;
            }
        }

        private void ProcessClosedBars()
        {
            if (_isProcessingClosedBars || _bars == null || _symbol == null || _bars.Count < 4)
                return;

            _isProcessingClosedBars = true;
            try
            {
                int lastClosedIdx = _bars.Count - 2;
                if (lastClosedIdx < 2)
                    return;

                int startIdx = -1;
                for (int i = lastClosedIdx; i >= 2; i--)
                {
                    DateTime tUtc = NormalizeUtc(_bars.OpenTimes[i]);
                    if (tUtc <= _lastProcessedBarOpenTimeUtc)
                    {
                        startIdx = i + 1;
                        break;
                    }
                }

                if (startIdx == -1)
                    startIdx = 2;

                if (startIdx > lastClosedIdx)
                    return;

                for (int idx = startIdx; idx <= lastClosedIdx; idx++)
                {
                    DateTime barOpenUtc = NormalizeUtc(_bars.OpenTimes[idx]);
                    if (barOpenUtc <= _lastProcessedBarOpenTimeUtc)
                        continue;

                    ProcessClosedBar(idx, barOpenUtc);
                    _lastProcessedBarOpenTimeUtc = barOpenUtc;
                }

                DateTime scheduleUtc = NormalizeUtc(Server.TimeInUtc);
                CheckCloseAllAtNewYorkTime(scheduleUtc, ConvertUtcToNy(scheduleUtc));
                if (RunningMode == RunningMode.RealTime)
                    SaveStateToLocalStorage(flushNow: false);
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("Bar processing warning (cBot remains active): {0}", ex.Message);
            }
            finally
            {
                _isProcessingClosedBars = false;
            }
        }

        private void ProcessClosedBar(int barIdx, DateTime barOpenUtc)
        {
            if (_bars == null || barIdx < 2 || barIdx >= _bars.Count)
                return;

            // Use deterministic bar close time (barOpenUtc + timeframe) to avoid market-gap/weekend look-ahead distortion
            DateTime barCloseUtc = barOpenUtc.AddMinutes(_tfMinutes);

            DateTime barOpenNy = ConvertUtcToNy(barOpenUtc);
            DateTime barCloseNy = ConvertUtcToNy(barCloseUtc);
            DateTime currentUtc = NormalizeUtc(Server.TimeInUtc);
            DateTime currentNy = ConvertUtcToNy(currentUtc);

            // Use bar close NY time for session boundary checks during catch-up, bounded by real-time server NY
            DateTime effectiveNy = barCloseNy <= currentNy ? barCloseNy : currentNy;
            DateTime effectiveUtc = barCloseUtc <= currentUtc ? barCloseUtc : currentUtc;

            EnsureCurrentTradingDay(barOpenNy);
            if (CheckCloseAllAtNewYorkTime(currentUtc, currentNy))
                return;

            // Check configured R before evaluating new candle patterns in case a catch-up bar existed
            EvaluateConfigurableRCancellations(effectiveUtc);

            // Check Trading End Time
            CheckTradingEndTime(effectiveUtc, effectiveNy);
            if (_tradingHaltedForDay)
                return;

            if (!IsValidBarOhlc(barIdx))
                return;

            // Step A: Advance existing active setups on this newly closed candle (strictly chronological)
            // Snapshot list because state transitions may modify setup state
            foreach (var setup in _setups.Where(s => s.TradingDateNy == _currentTradingDateNy).ToList())
            {
                if (IsPreEntryTerminalState(setup.State) || setup.State == SetupState.PositionOpened || setup.State == SetupState.SetupCompleted)
                    continue;

                UpdateActiveSetupOnClosedBar(setup, barIdx, barOpenUtc, barCloseUtc);
            }

            // Step B: detect the first valid C8 triplet ending on this closed candle.
            // C8 is now the setup seed; there is no M7 detection or M7-dependent state.
            DetectNewC8OnClosedBar(barIdx, effectiveNy);

            // Range Zone (new): compute/draw today's zone and refresh per-pattern visuals.
            if (EnableRangeZoneFilter)
                TryEnsureCurrentSessionRangeZone(barOpenUtc, barCloseUtc);
            UpdateRangeZoneDrawings(barIdx);

            // Extend drawings cleanly across active bars
            ExtendActiveSetupVisuals(barOpenUtc);
        }

        private void EnsureCurrentTradingDay(DateTime referenceNy)
        {
            DateTime referenceSessionDate = GetTradingSessionDateNy(referenceNy);

            if (_currentTradingDateNy == DateTime.MinValue)
            {
                _currentTradingDateNy = referenceSessionDate;
                _dailyTradesCount = CountBrokerTradesForNyDate(_currentTradingDateNy);
                if (_closeAllCompletedNyDate.Ticks == 0 || _closeAllCompletedNyDate.Date != referenceSessionDate)
                    _closeAllCompletedNyDate = DateTime.MinValue;
                _tradingHaltedForDay = _tradingHaltedForDay || IsCloseAllBlockingTrading(referenceNy);
                return;
            }

            if (referenceSessionDate <= _currentTradingDateNy)
                return;

            if (!_endOfDayCleaned)
            {
                DateTime nowUtc = NormalizeUtc(Server.TimeInUtc);
                bool retryDue = RunningMode != RunningMode.RealTime ||
                                (nowUtc - _lastEodCleanupRetryUtc).TotalSeconds >= 5.0;

                if (retryDue)
                {
                    _lastEodCleanupRetryUtc = nowUtc;
                    ExecuteEndOfTradingDayCleanup("NewTradingDayRollover", expireUnfilledSetups: true);
                }

                // Never prune tracking for a still-live broker order. Block the rollover and
                // keep retrying cancellation with backoff until the previous session is clean.
                if (!_endOfDayCleaned)
                {
                    if (EnableCloseAllAtNewYorkTime && IsCloseAllBlockingTrading(referenceNy))
                    {
                        DateTime closeUtc = NormalizeUtc(Server.TimeInUtc);
                        DateTime closeNy = ConvertUtcToNy(closeUtc);
                        bool closeAllHandled = CheckCloseAllAtNewYorkTime(closeUtc, closeNy);
                        _tradingHaltedForDay = _tradingHaltedForDay || closeAllHandled;
                        if (closeAllHandled)
                            return;
                    }

                    _tradingHaltedForDay = true;
                    return;
                }
            }

            ReconcileHistoricalOpenSetups();
            PruneCompletedHistoricalSetups();

            _currentTradingDateNy = referenceSessionDate;
            PruneOldRangeZones();
            _countedPositionIdsToday.Clear();
            _detectedC8Keys.Clear();
            _selfCancelOrderIds.Clear();
            _dailyTradesCount = CountBrokerTradesForNyDate(_currentTradingDateNy);
            if (_closeAllCompletedNyDate.Ticks == 0 || _closeAllCompletedNyDate.Date != referenceSessionDate)
                _closeAllCompletedNyDate = DateTime.MinValue;
            _closeAllCleanSinceUtc = DateTime.MinValue;
            _endOfDayCleaned = false;
            _tradingHaltedForDay = IsCloseAllBlockingTrading(referenceNy);
            _lastEodCleanupRetryUtc = DateTime.MinValue;

            if (EnableDetailedLogs)
            {
                Print("New Trading Day Started (NY): {0:yyyy-MM-dd} | Initial Daily Trades Count: {1}/{2}",
                    _currentTradingDateNy, _dailyTradesCount, GetEffectiveMaxDailyTrades());
            }

            if (RunningMode == RunningMode.RealTime)
                SaveStateToLocalStorage(flushNow: true);
        }

        private TimeSpan GetCloseAllTimeOfDay()
        {
            int h = Math.Max(0, Math.Min(23, CloseAllNewYorkHour));
            int m = Math.Max(0, Math.Min(59, CloseAllNewYorkMinute));
            return new TimeSpan(h, m, 0);
        }

        private bool IsCloseAllBlockingTrading(DateTime nyNow)
        {
            if (!EnableCloseAllAtNewYorkTime)
                return false;

            // Block from the cutoff through the end of that NY calendar date. The next
            // date starts unblocked before its own cutoff, including after-midnight times.
            return nyNow.TimeOfDay >= GetCloseAllTimeOfDay();
        }

        private bool CheckCloseAllAtNewYorkTime(DateTime currentUtc, DateTime nyNow)
        {
            // Optimization is read-only. RealTime and both backtest modes use their
            // broker simulator to flatten the account at the configured NY cutoff.
            if (!EnableCloseAllAtNewYorkTime || RunningMode == RunningMode.Optimization)
                return false;

            DateTime nyDate = nyNow.Date;
            if (nyNow.TimeOfDay < GetCloseAllTimeOfDay())
                return false;

            if (_closeAllCompletedNyDate == nyDate)
            {
                // A completed flatten already establishes the clean baseline. If a new
                // account trade appears after completion, close it immediately without
                // waiting for another two snapshot cycles.
                _closeAllCleanSinceUtc = currentUtc;
                if (!PendingOrders.Any(o => o != null) && !Positions.Any(p => p != null))
                    return true;
            }

            if (_isClosingAllAccountTrades)
                return true;

            if ((currentUtc - _lastCloseAllRetryUtc).TotalSeconds < 5.0)
                return true;

            _isClosingAllAccountTrades = true;
            _lastCloseAllRetryUtc = currentUtc;
            _tradingHaltedForDay = true;
            if (_closeAllCompletedNyDate != nyDate &&
                (_closeAllCleanSinceUtc.Ticks == 0 || _closeAllCleanSinceUtc.Date != nyDate))
                _closeAllCleanSinceUtc = DateTime.MinValue;
            if (_closeAllCompletedNyDate != nyDate)
                _closeAllCompletedNyDate = DateTime.MinValue;
            if (RunningMode == RunningMode.RealTime)
                SaveStateToLocalStorage(flushNow: true);

            try
            {
                List<PendingOrder> ordersToCancel = PendingOrders.Where(o => o != null).ToList();
                List<Position> positionsToClose = Positions.Where(p => p != null).ToList();
                bool allActionsConfirmed = true;
                int cancelledCount = 0;
                int closedCount = 0;

                // Cancel first so no new fill can be created while positions are being closed.
                // A successful broker response is confirmation even if its collection update
                // is asynchronous; disappearance alone is not trusted without fill/close evidence.
                foreach (PendingOrder order in ordersToCancel)
                {
                    try
                    {
                        MarkSelfCancelAttempt(order.Id);
                        TradeResult result = CancelPendingOrder(order);
                        if (result != null && result.IsSuccessful)
                            cancelledCount++;
                        else
                            allActionsConfirmed = false;
                    }
                    catch (Exception ex)
                    {
                        allActionsConfirmed = false;
                        Print("CRITICAL: Close-all-account failed to cancel PendingOrder {0}: {1}", order.Id, ex.Message);
                    }
                }

                foreach (Position position in positionsToClose)
                {
                    try
                    {
                        TradeResult result = ClosePosition(position);
                        if (result != null && result.IsSuccessful)
                            closedCount++;
                        else
                            allActionsConfirmed = false;
                    }
                    catch (Exception ex)
                    {
                        allActionsConfirmed = false;
                        Print("CRITICAL: Close-all-account failed to close Position {0}: {1}", position.Id, ex.Message);
                    }
                }

                bool stillHasAccountTrades = PendingOrders.Any(o => o != null) || Positions.Any(p => p != null);
                bool cleanupFinalized = false;
                if (allActionsConfirmed && !stillHasAccountTrades)
                {
                    // Synchronous broker events can fire during ClosePosition before the
                    // collection snapshot has settled. Verify again before acknowledging.
                    stillHasAccountTrades = PendingOrders.Any(o => o != null) || Positions.Any(p => p != null);
                }

                if (allActionsConfirmed && !stillHasAccountTrades)
                {
                    // Require two clean snapshots separated by the retry interval. This closes
                    // the common race where a fill lands just after the first flatten pass.
                    if (_closeAllCleanSinceUtc.Ticks == 0 || _closeAllCleanSinceUtc.Date != nyDate)
                    {
                        _closeAllCleanSinceUtc = currentUtc;
                        Print("Close-all-account clean snapshot at {0:yyyy-MM-dd HH:mm:ss} NY; verifying once more before completion.", nyNow);
                    }
                    else if ((currentUtc - _closeAllCleanSinceUtc).TotalSeconds >= 1.0)
                    {
                        bool finalAccountClean = !PendingOrders.Any(o => o != null) && !Positions.Any(p => p != null);
                        if (!finalAccountClean)
                        {
                            _closeAllCleanSinceUtc = DateTime.MinValue;
                            Print("CRITICAL: Close-all-account final verification found new account trades; retrying.", nyNow);
                            return true;
                        }

                        cleanupFinalized = CleanupBotTradesAfterCloseAll("CloseAllAccount", expireUnfilledSetups: true);
                        if (!cleanupFinalized)
                        {
                            _closeAllCleanSinceUtc = DateTime.MinValue;
                            Print("CRITICAL: Close-all-account local reconciliation is incomplete; retrying.", nyNow);
                            return true;
                        }

                        _closeAllCompletedNyDate = nyDate;
                        _endOfDayCleaned = true;
                        _closeAllCleanSinceUtc = DateTime.MinValue;
                        Print("Close-all-account completed at {0:yyyy-MM-dd HH:mm:ss} NY | CancelledOrders={1} | ClosedPositions={2}",
                            nyNow, cancelledCount, closedCount);
                        if (RunningMode == RunningMode.RealTime)
                            SaveStateToLocalStorage(flushNow: true);
                    }

                }
                else
                {
                    _closeAllCleanSinceUtc = DateTime.MinValue;
                    Print("CRITICAL: Close-all-account is incomplete at {0:yyyy-MM-dd HH:mm:ss} NY | CancelledOrders={1} | ClosedPositions={2} | AllActionsConfirmed={3} | TradesRemain={4}. Retrying.",
                        nyNow, cancelledCount, closedCount, allActionsConfirmed, stillHasAccountTrades);
                }
            }
            catch (Exception ex)
            {
                _closeAllCleanSinceUtc = DateTime.MinValue;
                Print("CRITICAL: Close-all-account execution error at {0:yyyy-MM-dd HH:mm:ss} NY: {1}. Retrying.", nyNow, ex);
            }
            finally
            {
                _isClosingAllAccountTrades = false;
            }

            return true;
        }

        private bool CleanupBotTradesAfterCloseAll(string reason, bool expireUnfilledSetups)
        {
            // Reconcile broker evidence first, then defer nonessential local cleanup until
            // a later pass so flattening is never delayed by file or chart operations.
            bool deferLocalCleanup = _isClosingAllAccountTrades;
            try
            {
                if (deferLocalCleanup)
                    RetryPositionProtectionGuards(NormalizeUtc(Server.TimeInUtc));
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("Close-all cleanup protection retry warning: {0}", ex.Message);
            }

            if (_setups.Any(s => s.State == SetupState.PositionOpened && s.PositionId > 0) &&
                !Positions.Any(p => p != null && _setups.Any(s => s.State == SetupState.PositionOpened && s.PositionId == p.Id)))
            {
                // If a close event was missed, reconcile only tracked PositionOpened
                // setups. Do not run the startup pending-order audit here: it can mutate
                // cancellation state while an unrelated bot position is being closed.
                if (RunningMode != RunningMode.RealTime)
                    ReconcileBrokerStateOnStart(_currentTradingDateNy);
                else
                {
                    // Poll history as a fallback if the broker did not deliver a close event.
                    // Require full aggregated close volume before accepting completion.
                    foreach (M7Setup openSetup in _setups.Where(s => s.State == SetupState.PositionOpened && s.PositionId > 0).ToList())
                    {
                        Position trackedPosition = Positions.FirstOrDefault(p => p != null && p.Id == openSetup.PositionId);
                        if (trackedPosition != null)
                            continue;

                        HistoricalTrade[] trackedClosedTrades = FindClosedTradesForSetup(openSetup);
                        if (trackedClosedTrades.Length > 0 && CompleteSetupFromClosedTrades(openSetup, trackedClosedTrades, "Closed_AccountCloseAll"))
                            continue;

                        _positionsRequiringProtection.Add(openSetup.PositionId);
                        return false;
                    }
                }
            }

            if (_isCancellingAllBotOrders)
                return false;

            if (!CancelAllBotPendingOrders(reason, SetupState.SetupExpired))
                return false;

            if (HasLiveOrUnresolvedBotOrders())
                return false;

            if (_orphanPendingOrderIds.Count > 0)
            {
                foreach (long orphanId in _orphanPendingOrderIds.ToList())
                {
                    if (PendingOrders.Any(o => o != null && o.Id == orphanId))
                        return false;
                    _orphanPendingOrderIds.Remove(orphanId);
                }
            }

            if (expireUnfilledSetups)
            {
                foreach (var setup in _setups.Where(s => s.TradingDateNy == _currentTradingDateNy).ToList())
                {
                    if (setup.State == SetupState.PositionOpened || setup.State == SetupState.SetupCompleted)
                        continue;

                    if (setup.PendingOrderId > 0)
                        continue;

                    // A missing live position is not proof it closed: retain it for later
                    // broker/event/history reconciliation instead of manufacturing CSV finality.
                    if (!IsPreEntryTerminalState(setup.State))
                    {
                        if (!TryReconcileMissingPendingOrder(setup))
                            return false;
                    }
                }
            }

            _endOfDayCleaned = true;
            if (!deferLocalCleanup)
            {
                CleanupDayChartDrawings(_currentTradingDateNy);
                if (RunningMode == RunningMode.RealTime)
                    SaveStateToLocalStorage(flushNow: true);
            }
            return true;
        }

        private void CheckTradingEndTime(DateTime currentUtc, DateTime currentNy)
        {
            // Scheduled flattening owns the account after its NY cutoff. Existing EOD
            // cleanup may expire this bot's unfilled setups, but it must never create a
            // competing cleanup loop after close-all has completed for the date.
            if (EnableCloseAllAtNewYorkTime && IsCloseAllBlockingTrading(currentNy))
            {
                _tradingHaltedForDay = true;
                if (_closeAllCompletedNyDate == currentNy.Date)
                    CleanupBotTradesAfterCloseAll("CloseAllAccount", expireUnfilledSetups: true);
                else if (!_isClosingAllAccountTrades && (currentUtc - _lastCloseAllRetryUtc).TotalSeconds >= 5.0)
                {
                    bool closeAllHandled = CheckCloseAllAtNewYorkTime(currentUtc, currentNy);
                    _tradingHaltedForDay = _tradingHaltedForDay || closeAllHandled;
                }
                return;
            }

            if (!EnableTradingEndTime)
            {
                if (_tradingHaltedForDay && !IsCloseAllBlockingTrading(currentNy) && !HasLiveOrUnresolvedBotOrders())
                {
                    _tradingHaltedForDay = false;
                    _endOfDayCleaned = false;
                    _lastEodCleanupRetryUtc = DateTime.MinValue;
                }
                return;
            }

            TimeSpan endTod = GetEndTimeOfDay();
            TimeSpan startTod = GetStartTimeOfDay();

            bool afterEndTime;
            if (endTod > startTod)
            {
                afterEndTime = currentNy.Date == _currentTradingDateNy && currentNy.TimeOfDay >= endTod;
            }
            else if (endTod < startTod)
            {
                // Overnight session (e.g., start 18:00, end 04:00):
                // Reset halt once the new session opens at startTod on the same calendar day
                afterEndTime = currentNy.TimeOfDay >= endTod && currentNy.TimeOfDay < startTod;
                if (!afterEndTime && _tradingHaltedForDay && currentNy.TimeOfDay >= startTod &&
                    !IsCloseAllBlockingTrading(currentNy) && !HasLiveOrUnresolvedBotOrders())
                {
                    _tradingHaltedForDay = false;
                    _endOfDayCleaned = false;
                    _lastEodCleanupRetryUtc = DateTime.MinValue;
                    return;
                }
            }
            else
            {
                return;
            }

            if (!afterEndTime)
            {
                // Parameter changes or an earlier cleanup attempt must not leave the bot
                // permanently halted when the current time is again inside the session.
                if (_tradingHaltedForDay && !IsCloseAllBlockingTrading(currentNy) && !HasLiveOrUnresolvedBotOrders())
                {
                    _tradingHaltedForDay = false;
                    _endOfDayCleaned = false;
                    _lastEodCleanupRetryUtc = DateTime.MinValue;
                }
                return;
            }

            if (_tradingHaltedForDay)
            {
                // If an earlier EOD pending cancel failed on the broker, retry with backoff until clean
                if (!_endOfDayCleaned)
                {
                    if (RunningMode != RunningMode.RealTime || (currentUtc - _lastEodCleanupRetryUtc).TotalSeconds >= 5.0)
                    {
                        _lastEodCleanupRetryUtc = currentUtc;
                        ExecuteEndOfTradingDayCleanup("TradingEndTimeReached_Retry", expireUnfilledSetups: true);
                    }
                }
                return;
            }

            _tradingHaltedForDay = true;
            _lastEodCleanupRetryUtc = currentUtc;
            ExecuteEndOfTradingDayCleanup("TradingEndTimeReached", expireUnfilledSetups: true);
        }

        private void ExecuteEndOfTradingDayCleanup(string reason, bool expireUnfilledSetups)
        {
            if (_endOfDayCleaned)
                return;

            if (EnableDetailedLogs)
                Print("End of Trading Day Cleanup ({0}) | NY Date: {1:yyyy-MM-dd}", reason, _currentTradingDateNy);

            // Cancel all unfilled pending orders of THIS bot only (never touch open positions or other bots)
            bool allBotOrdersCancelled = CancelAllBotPendingOrders(reason, SetupState.SetupExpired);

            if (expireUnfilledSetups)
            {
                foreach (var setup in _setups.Where(s => s.TradingDateNy == _currentTradingDateNy).ToList())
                {
                    if (setup.State == SetupState.PositionOpened || setup.State == SetupState.SetupCompleted)
                        continue;

                    // Any unresolved order ID keeps its setup tracked, even if one broker
                    // snapshot omits the order. EvaluateConfigurableRCancellations will reconcile or expire
                    // it only after fill/close evidence or a confirmed disappearance.
                    if (setup.PendingOrderId > 0)
                        continue;

                    if (!IsPreEntryTerminalState(setup.State))
                    {
                        setup.PendingOrderId = 0;
                        setup.State = SetupState.SetupExpired;
                        setup.OrderStatus = "ExpiredAtTradingEnd";
                        setup.InvalidationReason = reason;
                        RecordSetupCsvIfFinal(setup);
                    }
                }
            }

            // Section 16: Clear current/past day visual objects from chart while keeping open position tracking data intact
            CleanupDayChartDrawings(_currentTradingDateNy);

            // Mark fully cleaned only when no unfilled bot pending orders remain live on the broker
            _endOfDayCleaned = allBotOrdersCancelled;

            if (RunningMode == RunningMode.RealTime)
                SaveStateToLocalStorage(flushNow: true);
        }

        #endregion

        #region C8 Detection & Golden FVG (M8)

        // C8 is now the setup seed. M7 detection, M7 close rules, M7 in-range
        // gates, liquidity sweeps and C8-before/after-M7 timing are not used.
        private void DetectNewC8OnClosedBar(int c3Idx, DateTime currentNyTime)
        {
            if (c3Idx < 2 || !IsValidSymbolSpecs() || !IsRangeZoneEnabled())
                return;

            if (_dailyTradesCount >= GetEffectiveMaxDailyTrades())
                return;

            int c1Idx = c3Idx - 2;
            int c2Idx = c3Idx - 1;
            if (!IsValidBarOhlc(c1Idx) || !IsValidBarOhlc(c2Idx) || !IsValidBarOhlc(c3Idx))
                return;

            DateTime c1OpenUtc = NormalizeUtc(_bars.OpenTimes[c1Idx]);
            DateTime c3OpenUtc = NormalizeUtc(_bars.OpenTimes[c3Idx]);
            DateTime c1OpenNy = ConvertUtcToNy(c1OpenUtc);
            if (GetTradingSessionDateNy(c1OpenNy) != _currentTradingDateNy)
                return;
            if (!IsComponentTimeInTradingWindow(c1OpenNy, currentNyTime))
                return;

            List<RangeZoneInfo> zones;
            string rangeReason;
            DateTime c3CloseUtc = c3OpenUtc.AddMinutes(_tfMinutes);
            if (!TryGetRangeZones(_currentTradingDateNy, c3CloseUtc, out zones, out rangeReason))
                return;

            double c1High = NormalizePrice(_bars.HighPrices[c1Idx]);
            double c1Low = NormalizePrice(_bars.LowPrices[c1Idx]);
            double c3High = NormalizePrice(_bars.HighPrices[c3Idx]);
            double c3Low = NormalizePrice(_bars.LowPrices[c3Idx]);
            double minGap = _symbol.TickSize * 0.5;

            // A triplet can be either bullish or bearish, never both.
            if ((c1Low - c3High) >= minGap)
                TryCreateSetupFromC8(c1Idx, c2Idx, c3Idx, false, zones);
            else if ((c3Low - c1High) >= minGap)
                TryCreateSetupFromC8(c1Idx, c2Idx, c3Idx, true, zones);
        }

        private bool IsComponentTimeInTradingWindow(DateTime componentNy, DateTime currentNy)
        {
            TimeSpan startTod = GetStartTimeOfDay();
            if (!EnableTradingEndTime)
                return componentNy.TimeOfDay >= startTod;

            TimeSpan endTod = GetEndTimeOfDay();
            if (endTod > startTod)
            {
                return componentNy.TimeOfDay >= startTod && componentNy.TimeOfDay < endTod &&
                       currentNy.TimeOfDay < endTod;
            }
            if (endTod < startTod)
            {
                bool componentInWindow = componentNy.TimeOfDay >= startTod || componentNy.TimeOfDay < endTod;
                bool currentInWindow = currentNy.TimeOfDay >= startTod || currentNy.TimeOfDay < endTod;
                return componentInWindow && currentInWindow;
            }
            return componentNy.TimeOfDay >= startTod;
        }

        private void TryCreateSetupFromC8(
            int c1Idx,
            int c2Idx,
            int c3Idx,
            bool c8Bullish,
            List<RangeZoneInfo> zones)
        {
            TradeType tradeDirection = c8Bullish ? TradeType.Sell : TradeType.Buy;
            if ((tradeDirection == TradeType.Buy && !EnableBuy) ||
                (tradeDirection == TradeType.Sell && !EnableSell))
                return;

            // Chronological processing plus this guard makes the first valid C8 for
            // each trade direction win; later C8s cannot replace an active setup.
            // RangeValidityMode has already reduced zones to the permitted set.
            bool hasActiveSetup = _setups.Any(s =>
                s.TradingDateNy == _currentTradingDateNy &&
                s.Direction == tradeDirection &&
                s.C8Found &&
                !IsPreEntryTerminalState(s.State) &&
                s.State != SetupState.SetupCompleted);
            if (hasActiveSetup)
                return;

            bool requiredRangeBullish = tradeDirection == TradeType.Buy;
            RangeZoneInfo selectedRange = zones
                .Where(z => z != null && z.Bullish == requiredRangeBullish &&
                            IsC8RangeInOutValid(c1Idx, c2Idx, c3Idx, z))
                .OrderBy(z => z.C1OpenTimeUtc)
                .FirstOrDefault();
            if (selectedRange == null)
                return;

            DateTime c1OpenUtc = NormalizeUtc(_bars.OpenTimes[c1Idx]);
            string key = string.Format(CultureInfo.InvariantCulture, "{0}|{1:o}", tradeDirection, c1OpenUtc);
            if (!_detectedC8Keys.Add(key))
                return;

            CreateSetupFromC8(c1Idx, c2Idx, c3Idx, c8Bullish, selectedRange);
        }

        private M7Setup CreateSetupFromC8(
            int c1Idx,
            int c2Idx,
            int c3Idx,
            bool c8Bullish,
            RangeZoneInfo selectedRange)
        {
            double c1High = NormalizePrice(_bars.HighPrices[c1Idx]);
            double c1Low = NormalizePrice(_bars.LowPrices[c1Idx]);
            double c3High = NormalizePrice(_bars.HighPrices[c3Idx]);
            double c3Low = NormalizePrice(_bars.LowPrices[c3Idx]);
            DateTime c1OpenUtc = NormalizeUtc(_bars.OpenTimes[c1Idx]);
            DateTime c3OpenUtc = NormalizeUtc(_bars.OpenTimes[c3Idx]);

            double gapLow = c8Bullish ? c1High : c3High;
            double gapHigh = c8Bullish ? c3Low : c1Low;
            // User-confirmed asymmetric break level:
            // bullish C8 => Low(C1); bearish C8 => High(C3).
            double breakLevel = c8Bullish ? c1Low : c3High;
            TradeType tradeDirection = selectedRange.Bullish ? TradeType.Buy : TradeType.Sell;

            var setup = new M7Setup
            {
                Id = _nextSetupId++,
                TradingDateNy = _currentTradingDateNy,
                Direction = tradeDirection,
                State = SetupState.C8Formed,
                C8Found = true,
                C8C1OpenTimeUtc = c1OpenUtc,
                C8C3OpenTimeUtc = c3OpenUtc,
                C8GapLow = NormalizePrice(gapLow),
                C8GapHigh = NormalizePrice(gapHigh),
                C8BreakLevel = NormalizePrice(breakLevel),
                SelectedRangeC1OpenTimeUtc = selectedRange.C1OpenTimeUtc,
                SelectedRangeBullish = selectedRange.Bullish,
                OrderStatus = "C8Formed"
                // Legacy M7/liquidity fields intentionally remain at their defaults:
                // they are serialized only for old-record readability, never used as inputs.
            };

            _setups.Add(setup);
            DrawC8Visuals(setup);

            if (EnableDetailedLogs)
            {
                Print("C8 Formed | SetupId={0} | C8 Type={1} | Trade Direction={2} | Range C1={3:o} | Break Level={4} | Gap=[{5}..{6}]",
                    setup.Id,
                    c8Bullish ? "Bullish" : "Bearish",
                    tradeDirection,
                    selectedRange.C1OpenTimeUtc,
                    FormatPrice(setup.C8BreakLevel),
                    FormatPrice(setup.C8GapLow),
                    FormatPrice(setup.C8GapHigh));
            }
            return setup;
        }

        private void UpdateActiveSetupOnClosedBar(M7Setup setup, int barIdx, DateTime barOpenUtc, DateTime barCloseUtc)
        {
            if (setup == null || !setup.C8Found || !setup.C8C3OpenTimeUtc.HasValue)
                return;
            if (barOpenUtc <= setup.C8C3OpenTimeUtc.Value)
                return;
            if (!IsValidBarOhlc(barIdx) || !IsValidSymbolSpecs() || barIdx < 2)
                return;
            if (_dailyTradesCount >= GetEffectiveMaxDailyTrades())
                return;

            int c1Idx = barIdx - 2;
            int c2Idx = barIdx - 1;
            int c3Idx = barIdx;
            if (!IsValidBarOhlc(c1Idx) || !IsValidBarOhlc(c2Idx) || !IsValidBarOhlc(c3Idx))
                return;

            DateTime m8C1OpenUtc = NormalizeUtc(_bars.OpenTimes[c1Idx]);
            // C8 must be complete before M8 starts.
            if (m8C1OpenUtc <= setup.C8C3OpenTimeUtc.Value)
                return;
            if (setup.LastGoldenFvg != null &&
                NormalizeUtc(_bars.OpenTimes[c3Idx]) <= setup.LastGoldenFvg.C3OpenTimeUtc)
                return;

            GoldenFvgInfo candidate = TryBuildQualifiedGoldenFvg(setup, c1Idx, c2Idx, c3Idx);
            if (candidate != null)
                HandleGoldenFvgConfirmed(setup, candidate);
        }

        // Returns the exact bar index for a UTC open time in the configured TradingTimeframe.
        private int FindBarIndexByOpenTime(DateTime openTimeUtc)
        {
            if (_bars == null || _bars.Count == 0)
                return -1;

            DateTime target = NormalizeUtc(openTimeUtc);
            int low = 0;
            int high = _bars.Count - 1;
            while (low <= high)
            {
                int mid = low + (high - low) / 2;
                DateTime candidate = NormalizeUtc(_bars.OpenTimes[mid]);
                int comparison = candidate.CompareTo(target);
                if (comparison == 0)
                    return mid;
                if (comparison < 0)
                    low = mid + 1;
                else
                    high = mid - 1;
            }
            return -1;
        }

        private bool DoesCandleCrossLevel(int barIdx, double level)
        {
            if (!IsValidBarOhlc(barIdx))
                return true;

            double open = NormalizePrice(_bars.OpenPrices[barIdx]);
            double high = NormalizePrice(_bars.HighPrices[barIdx]);
            double low = NormalizePrice(_bars.LowPrices[barIdx]);
            double close = NormalizePrice(_bars.ClosePrices[barIdx]);
            double eps = GetPriceEpsilon();

            // Touching the level is allowed; crossing it is not. Open/close are
            // included explicitly as requested, although they lie inside high/low.
            return (low < level - eps && high > level + eps) ||
                   (open < level - eps && close > level + eps) ||
                   (close < level - eps && open > level + eps);
        }

        private GoldenFvgInfo TryBuildQualifiedGoldenFvg(M7Setup setup, int c1Idx, int c2Idx, int c3Idx)
        {
            if (setup == null || !setup.C8Found || !setup.C8C3OpenTimeUtc.HasValue)
                return null;
            if (!IsValidSymbolSpecs() || !IsValidBarOhlc(c1Idx) || !IsValidBarOhlc(c2Idx) || !IsValidBarOhlc(c3Idx))
                return null;
            if (NormalizeUtc(_bars.OpenTimes[c1Idx]) < GetSessionStartUtc(setup.TradingDateNy))
                return null;
            if (NormalizeUtc(_bars.OpenTimes[c1Idx]) <= setup.C8C3OpenTimeUtc.Value)
                return null;

            double c1High = NormalizePrice(_bars.HighPrices[c1Idx]);
            double c1Low = NormalizePrice(_bars.LowPrices[c1Idx]);
            double c3High = NormalizePrice(_bars.HighPrices[c3Idx]);
            double c3Low = NormalizePrice(_bars.LowPrices[c3Idx]);
            double minGap = _symbol.TickSize * 0.5;
            bool isBull = setup.Direction == TradeType.Buy;

            // M8 is the first standard three-candle FVG in the selected range direction,
            // opposite to C8. No close, liquidity, progression or mandatory in-range gate.
            if (isBull)
            {
                if ((c3Low - c1High) < minGap)
                    return null;
            }
            else
            {
                if ((c1Low - c3High) < minGap)
                    return null;
            }

            double gapLow = isBull ? c1High : c3High;
            double gapHigh = isBull ? c3Low : c1Low;

            // The break level must be inside the golden gap. The limit order itself
            // is independently placed at GapStart or GapEnd below.
            if (setup.C8BreakLevel <= gapLow || setup.C8BreakLevel >= gapHigh)
                return null;

            // No candle body, open/close, or shadow of the M8 triplet may cross
            // the C8 break level.
            if (DoesCandleCrossLevel(c1Idx, setup.C8BreakLevel) ||
                DoesCandleCrossLevel(c2Idx, setup.C8BreakLevel) ||
                DoesCandleCrossLevel(c3Idx, setup.C8BreakLevel))
                return null;

            RangeZoneInfo selectedRange;
            string rangeReason;
            if (!TryGetRangeZoneForSetup(setup, c3Idx, out selectedRange, out rangeReason))
                return null;

            // Close rules are removed, so confirmation is always C3.
            int confirmPos = 3;
            int confirmIdx = c3Idx;

            double rawEntry;
            if (LimitPlacement == GoldenLimitPlacement.GapStart)
                rawEntry = isBull ? c1High : c1Low;
            else
                rawEntry = isBull ? c3Low : c3High; // GapEnd (default)

            double rawSl = isBull ? c1Low : c1High;
            double entry = NormalizePrice(rawEntry);
            double originalSl = NormalizePrice(rawSl);
            double safeManualSpread = (double.IsNaN(ManualSpreadForSl) || double.IsInfinity(ManualSpreadForSl) || ManualSpreadForSl < 0)
                ? 0.0
                : ManualSpreadForSl;

            double risk = isBull ? (entry - originalSl) : (originalSl - entry);
            double sl = NormalizePrice(isBull ? (originalSl - safeManualSpread * _symbol.PipSize) : (originalSl + safeManualSpread * _symbol.PipSize));
            if (double.IsNaN(risk) || double.IsInfinity(risk) || risk <= _symbol.TickSize * 0.5)
                return null;

            double rr = GetRiskRewardRatio();
            double tp = NormalizePrice(isBull ? (entry + risk * rr) : (entry - risk * rr));
            double rMultiple = GetCancelLimitAtR();
            // OneRPrice retains its persisted name, but now stores the configurable R level.
            double oneR = NormalizePrice(isBull ? (entry + risk * rMultiple) : (entry - risk * rMultiple));

            double eps = GetPriceEpsilon();
            bool pricesValid = entry > 0 && sl > 0 && tp > 0 && oneR > 0 &&
                !double.IsNaN(entry) && !double.IsNaN(sl) && !double.IsNaN(tp) && !double.IsNaN(oneR) &&
                (isBull ? (sl < entry - eps && tp > entry + eps && oneR > entry + eps)
                        : (sl > entry + eps && tp < entry - eps && oneR < entry - eps));
            if (!pricesValid)
                return null;

            return new GoldenFvgInfo
            {
                SequenceNumber = setup.GoldenFvgs.Count + 1,
                C1OpenTimeUtc = NormalizeUtc(_bars.OpenTimes[c1Idx]),
                C2OpenTimeUtc = NormalizeUtc(_bars.OpenTimes[c2Idx]),
                C3OpenTimeUtc = NormalizeUtc(_bars.OpenTimes[c3Idx]),
                ConfirmCandleOpenTimeUtc = NormalizeUtc(_bars.OpenTimes[confirmIdx]),
                ConfirmCandlePositionInFvg = confirmPos,
                GapLow = NormalizePrice(gapLow),
                GapHigh = NormalizePrice(gapHigh),
                EntryPrice = entry,
                StopLossPrice = sl,
                TakeProfitPrice = tp,
                OneRPrice = oneR,
                RiskRewardRatio = rr
            };
        }

        private void HandleGoldenFvgConfirmed(M7Setup setup, GoldenFvgInfo gfvg)
        {
            if (!IsValidMarketQuote())
            {
                if (EnableDetailedLogs)
                    Print("Skipping Golden FVG confirmation due to invalid market quote | SetupId={0} | Bid={1} Ask={2}", setup.Id, _symbol.Bid, _symbol.Ask);
                return;
            }

            bool hadPending = setup.PendingOrderId > 0;

            // Cancel any earlier unfilled pending order BEFORE mutating LastGoldenFvg/State so a failed cancel never orphans configured-R tracking
            if (hadPending)
            {
                var existingOrder = PendingOrders.FirstOrDefault(o =>
                    o != null && o.Id == setup.PendingOrderId &&
                    string.Equals(o.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                    o.Label == _effectiveLabel);

                if (existingOrder == null)
                {
                    // The order may have filled or closed between callbacks. Never replace it
                    // until both open-position and closed-history reconciliation are clean.
                    if (TryReconcileMissingPendingOrder(setup))
                        return;

                    setup.PendingOrderId = 0;
                    setup.ConsecutiveCancelFailures = 0;
                    setup.LastCancelAttemptUtc = DateTime.MinValue;
                }
                else
                {
                    MarkSelfCancelAttempt(existingOrder.Id);
                    var cancelResult = CancelPendingOrder(existingOrder);
                    if (cancelResult == null || !cancelResult.IsSuccessful)
                    {
                        var filledPos = FindPositionForSetup(setup);
                        if (filledPos != null)
                        {
                            HandleSetupPositionOpened(setup, filledPos);
                            return;
                        }

                        if (EnableDetailedLogs)
                            Print("WARNING: Failed to cancel previous pending order {0} for SetupId={1}: {2}. Retaining previous pending order tracking.",
                                existingOrder.Id, setup.Id, (cancelResult != null && cancelResult.Error.HasValue) ? cancelResult.Error.Value.ToString() : "Unknown");
                        return;
                    }

                    // A fill can win the race immediately after a successful cancel response.
                    if (TryReconcileMissingPendingOrder(setup))
                        return;

                    setup.PendingOrderId = 0;
                    setup.ConsecutiveCancelFailures = 0;
                    setup.LastCancelAttemptUtc = DateTime.MinValue;
                    if (EnableDetailedLogs)
                        Print("Previous Golden FVG Replaced | SetupId={0} | Cancelled OrderId={1}", setup.Id, existingOrder.Id);
                }
            }

            // Commit new Golden FVG only after any prior pending order has been cleanly cancelled
            setup.GoldenFvgs.Add(gfvg);
            setup.LastGoldenFvg = gfvg;
            setup.State = SetupState.GoldenFVGConfirmed;

            if (EnableDetailedLogs)
            {
                Print("Golden FVG Confirmed | SetupId={0} | M8#{1} | Entry={2} | SL={3} | TP={4} | CancelAtR={5} | RR=1:{6:0.##}",
                    setup.Id,
                    gfvg.SequenceNumber,
                    FormatPrice(gfvg.EntryPrice),
                    FormatPrice(gfvg.StopLossPrice),
                    FormatPrice(gfvg.TakeProfitPrice),
                    FormatPrice(gfvg.OneRPrice),
                    gfvg.RiskRewardRatio);
            }

            // Redraw M8 + Entry/SL/TP for latest Golden FVG
            DrawGoldenFvgVisuals(setup);

            double eps = GetPriceEpsilon();

            // Check if configured R is already hit right at confirmation before submitting order
            bool alreadyAtConfiguredR = setup.Direction == TradeType.Buy
                ? _symbol.Bid >= gfvg.OneRPrice - eps
                : _symbol.Ask <= gfvg.OneRPrice + eps;

            if (alreadyAtConfiguredR)
            {
                setup.State = SetupState.PendingOrderCancelledAt1R;
                setup.OrderStatus = "ExpiredAtConfiguredRBeforePlacement";
                setup.InvalidationReason = "PriceAlreadyAtConfiguredRAtM8Confirmation";
                if (EnableDetailedLogs)
                    Print("Pending Order Cancelled at configured R (Before Placement) | SetupId={0} | Bid={1} Ask={2} R={3}",
                        setup.Id, FormatPrice(_symbol.Bid), FormatPrice(_symbol.Ask), FormatPrice(gfvg.OneRPrice));
                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);
                return;
            }

            TryPlacePendingOrderForSetup(setup, gfvg, hadPending);
        }

        // ================= Range Zone filter (NEW - replaces Pre-Start Range) =================
        // Implemented in the Range Zone region below: progression gates M7/C8/M8; the selectable
        // touch filter is evaluated at the M8 stage (Condition 4b).

        #endregion

        #region Order Placement, Money Management & Configurable R Cancellation

        private void TryPlacePendingOrderForSetup(M7Setup setup, GoldenFvgInfo gfvg, bool isReplacement)
        {
            DateTime guardUtc = NormalizeUtc(Server.TimeInUtc);
            DateTime guardNy = ConvertUtcToNy(guardUtc);
            if (IsCloseAllBlockingTrading(guardNy))
            {
                setup.State = SetupState.SetupExpired;
                setup.OrderStatus = "SkippedCloseAllWindow";
                setup.InvalidationReason = "CloseAllAccountSchedule";
                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);
                return;
            }

            if (!HasDailyTradeCapacity())
            {
                setup.State = SetupState.SetupExpired;
                setup.OrderStatus = "SkippedMaxDailyTrades";
                setup.InvalidationReason = "MaximumDailyTradesOrPendingCapacityReached";
                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);
                return;
            }

            if (TryReconcileMissingPendingOrder(setup))
                return;

            if (setup.State == SetupState.PositionOpened || setup.State == SetupState.SetupCompleted)
                return;

            if (!_symbol.IsTradingEnabled)
            {
                setup.State = SetupState.SetupExpired;
                setup.OrderStatus = "SymbolTradingDisabled";
                setup.InvalidationReason = "SymbolTradingDisabled";
                if (EnableDetailedLogs)
                    Print("Order Skipped | SetupId={0} | Symbol trading is currently disabled on broker for {1}", setup.Id, _symbol.Name);
                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);
                return;
            }

            if (!IsValidMarketQuote() || !IsValidSymbolSpecs())
            {
                setup.State = SetupState.SetupExpired;
                setup.OrderStatus = "InvalidMarketQuote";
                setup.InvalidationReason = "InvalidBidAskOrSymbolSpecs";
                if (EnableDetailedLogs)
                    Print("Order Skipped | SetupId={0} | Invalid quote Bid={1} Ask={2}", setup.Id, _symbol.Bid, _symbol.Ask);
                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);
                return;
            }

            double eps = GetPriceEpsilon();

            // Section 9 & 19: Never shift Entry if market has already crossed Entry for a Limit order
            if (setup.Direction == TradeType.Buy)
            {
                if (_symbol.Ask <= gfvg.EntryPrice + eps)
                {
                    setup.State = SetupState.SetupExpired;
                    setup.OrderStatus = "EntryAlreadyCrossed";
                    setup.InvalidationReason = string.Format(CultureInfo.InvariantCulture, "Ask({0}) <= BuyLimitEntry({1})", FormatPrice(_symbol.Ask), FormatPrice(gfvg.EntryPrice));
                    if (EnableDetailedLogs)
                        Print("Setup Non-Executable | SetupId={0} | {1}", setup.Id, setup.InvalidationReason);
                    UpdateSetupStatusVisual(setup);
                    RecordSetupCsvIfFinal(setup);
                    return;
                }
            }
            else
            {
                if (_symbol.Bid >= gfvg.EntryPrice - eps)
                {
                    setup.State = SetupState.SetupExpired;
                    setup.OrderStatus = "EntryAlreadyCrossed";
                    setup.InvalidationReason = string.Format(CultureInfo.InvariantCulture, "Bid({0}) >= SellLimitEntry({1})", FormatPrice(_symbol.Bid), FormatPrice(gfvg.EntryPrice));
                    if (EnableDetailedLogs)
                        Print("Setup Non-Executable | SetupId={0} | {1}", setup.Id, setup.InvalidationReason);
                    UpdateSetupStatusVisual(setup);
                    RecordSetupCsvIfFinal(setup);
                    return;
                }
            }

            // Section 19: Check broker minimum stop loss / take profit distances
            if (!ValidateBrokerStopDistances(gfvg.EntryPrice, gfvg.StopLossPrice, gfvg.TakeProfitPrice, out string distReason))
            {
                setup.State = SetupState.SetupExpired;
                setup.OrderStatus = "MinDistanceViolation";
                setup.InvalidationReason = distReason;
                if (EnableDetailedLogs)
                    Print("Order Validation Failed | SetupId={0} | {1}", setup.Id, distReason);
                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);
                return;
            }

            // Section 13: Calculate exact risk-based position size
            double volumeUnits = CalculateVolumeUnits(gfvg.EntryPrice, gfvg.StopLossPrice, out string volError);
            if (volumeUnits <= 0)
            {
                setup.State = SetupState.SetupExpired;
                setup.OrderStatus = "InvalidVolume";
                setup.InvalidationReason = volError;
                if (EnableDetailedLogs)
                    Print("Volume Calculation Failed | SetupId={0} | {1}", setup.Id, volError);
                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);
                return;
            }

            double slPips = Math.Abs(gfvg.EntryPrice - gfvg.StopLossPrice) / _symbol.PipSize;
            double tpPips = Math.Abs(gfvg.TakeProfitPrice - gfvg.EntryPrice) / _symbol.PipSize;

            if (double.IsNaN(slPips) || double.IsInfinity(slPips) || slPips <= 0 ||
                double.IsNaN(tpPips) || double.IsInfinity(tpPips) || tpPips <= 0)
            {
                setup.State = SetupState.SetupExpired;
                setup.OrderStatus = "InvalidProtectionPips";
                setup.InvalidationReason = "NonPositiveOrNaNSlTpPips";
                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);
                return;
            }

            // Last-moment guards against a fill/count change while validation and sizing ran.
            if (!HasDailyTradeCapacity() || FindPositionForSetup(setup) != null)
            {
                if (FindPositionForSetup(setup) != null)
                    HandleSetupPositionOpened(setup, FindPositionForSetup(setup));
                else
                {
                    setup.State = SetupState.SetupExpired;
                    setup.OrderStatus = "SkippedMaxDailyTrades";
                    setup.InvalidationReason = "MaximumDailyTradesReachedBeforeSubmission";
                    UpdateSetupStatusVisual(setup);
                    RecordSetupCsvIfFinal(setup);
                }
                return;
            }

            // Include the C8 timestamp so a lost/corrupted local state cannot make a new
            // setup collide with an old historical trade that reused the same numeric IDs.
            DateTime c8CommentTime = setup.C8C1OpenTimeUtc.HasValue
                ? setup.C8C1OpenTimeUtc.Value
                : (setup.C8C3OpenTimeUtc.HasValue ? setup.C8C3OpenTimeUtc.Value : DateTime.MinValue);
            string comment = string.Format(CultureInfo.InvariantCulture, "M7GF_S{0}_G{1}_{2:yyyyMMddHHmm}",
                setup.Id, gfvg.SequenceNumber, c8CommentTime);
            setup.VolumeUnits = volumeUnits;
            setup.OrderComment = comment;

            // Use non-obsolete PlaceLimitOrder overload with ProtectionType.Relative (pips) for cTrader 5.x
            TradeResult result;
            try
            {
                result = PlaceLimitOrder(
                    setup.Direction,
                    _symbol.Name,
                    volumeUnits,
                    gfvg.EntryPrice,
                    _effectiveLabel,
                    slPips,
                    tpPips,
                    ProtectionType.Relative,
                    null,
                    comment);
            }
            catch (Exception ex)
            {
                // The request may have reached the broker even though no response was returned.
                // Enter a fail-closed pending state; the next configured-R pass will find by comment and
                // cancel any such order, or expire the setup if no order exists.
                setup.PendingOrderId = 0;
                setup.State = isReplacement ? SetupState.PendingOrderReplaced : SetupState.PendingOrderPlaced;
                setup.OrderStatus = "PlacementExceptionUnknown";
                setup.InvalidationReason = string.Format(CultureInfo.InvariantCulture, "PlaceLimitOrderException:{0}", ex.Message);
                if (EnableDetailedLogs)
                    Print("CRITICAL: Exception submitting pending order for SetupId={0}: {1}. Entering fail-closed reconciliation state.", setup.Id, ex.Message);
                if (RunningMode == RunningMode.RealTime)
                    SaveStateToLocalStorage(flushNow: true);
                return;
            }

            PendingOrder submittedOrder = result != null ? result.PendingOrder : null;
            if (submittedOrder == null)
            {
                submittedOrder = PendingOrders.FirstOrDefault(o =>
                    o != null && o.Id > 0 &&
                    string.Equals(o.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                    o.Label == _effectiveLabel &&
                    o.Comment == comment);
            }

            if (submittedOrder == null)
            {
                string errText = (result != null && result.Error.HasValue) ? result.Error.Value.ToString() : "NullResult";
                setup.State = SetupState.SetupExpired;
                setup.OrderStatus = "OrderRejected";
                setup.InvalidationReason = string.Format(CultureInfo.InvariantCulture, "PlaceLimitOrderFailed:{0}", errText);
                if (EnableDetailedLogs)
                    Print("Pending Order Rejected | SetupId={0} | Error={1} | Entry={2} | SL={3} | TP={4} | Vol={5}",
                        setup.Id, errText, FormatPrice(gfvg.EntryPrice), FormatPrice(gfvg.StopLossPrice), FormatPrice(gfvg.TakeProfitPrice), volumeUnits);
                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);
                return;
            }

            setup.PendingOrderId = submittedOrder.Id;
            setup.ConsecutiveCancelFailures = 0;
            setup.LastCancelAttemptUtc = DateTime.MinValue;
            setup.State = isReplacement ? SetupState.PendingOrderReplaced : SetupState.PendingOrderPlaced;
            setup.OrderStatus = (result != null && result.IsSuccessful)
                ? (isReplacement ? "PendingReplaced" : "PendingPlaced")
                : "PendingRecoveredAfterUnconfirmedResult";

            if (!ValidateSubmittedPendingOrder(submittedOrder, setup, gfvg, volumeUnits, out string validationReason))
            {
                setup.OrderStatus = "PendingOrderValidationFailed";
                setup.InvalidationReason = validationReason;
                MarkSelfCancelAttempt(submittedOrder.Id);
                TradeResult cancelResult = CancelPendingOrder(submittedOrder);

                bool orderGone = PendingOrders.FirstOrDefault(o => o != null && o.Id == submittedOrder.Id) == null;
                bool cancelConfirmed = orderGone &&
                    ((cancelResult != null && cancelResult.IsSuccessful) ||
                     (cancelResult != null && cancelResult.Error == ErrorCode.EntityNotFound));

                if (cancelConfirmed)
                {
                    setup.PendingOrderId = 0;
                    setup.State = SetupState.SetupExpired;
                    setup.OrderStatus = "RejectedInvalidPendingOrder";
                    UpdateSetupStatusVisual(setup);
                    RecordSetupCsvIfFinal(setup);
                }
                else
                {
                    // Keep tracking the invalid order so configured-R/EOD cancellation continues.
                    if (EnableDetailedLogs)
                        Print("CRITICAL: Submitted pending order {0} failed validation ({1}) and cancellation failed. Tracking retained for emergency cancellation.",
                            submittedOrder.Id, validationReason);
                }

                if (RunningMode == RunningMode.RealTime)
                    SaveStateToLocalStorage(flushNow: true);
                return;
            }

            if (EnableDetailedLogs)
            {
                Print("Pending Order Submitted | SetupId={0} | OrderId={1} | {2} Limit | Entry={3} | SL={4} ({5:0.##} pips) | TP={6} ({7:0.##} pips) | Volume={8} ({9:0.###} lots)",
                    setup.Id,
                    setup.PendingOrderId,
                    setup.Direction,
                    FormatPrice(submittedOrder.TargetPrice),
                    submittedOrder.StopLoss.HasValue ? FormatPrice(submittedOrder.StopLoss.Value) : FormatPrice(gfvg.StopLossPrice),
                    slPips,
                    submittedOrder.TakeProfit.HasValue ? FormatPrice(submittedOrder.TakeProfit.Value) : FormatPrice(gfvg.TakeProfitPrice),
                    tpPips,
                    volumeUnits,
                    _symbol.VolumeInUnitsToQuantity(volumeUnits));
            }

            UpdateSetupStatusVisual(setup);
            if (RunningMode == RunningMode.RealTime)
                SaveStateToLocalStorage(flushNow: true);
        }

        private bool ValidateBrokerStopDistances(double entry, double sl, double tp, out string reason)
        {
            reason = string.Empty;

            if (!IsValidSymbolSpecs())
            {
                reason = "InvalidSymbolPipOrTickSize";
                return false;
            }

            if (!IsFiniteDouble(entry) || !IsFiniteDouble(sl) || !IsFiniteDouble(tp) ||
                entry <= 0 || sl <= 0 || tp <= 0)
            {
                reason = "NonPositiveOrNonFiniteProtectionPrices";
                return false;
            }

            double slDistPrice = Math.Abs(entry - sl);
            double tpDistPrice = Math.Abs(tp - entry);

            double minSlPrice = 0;
            double minTpPrice = 0;
            double rawMinSl = double.IsNaN(_symbol.MinStopLossDistance) || double.IsInfinity(_symbol.MinStopLossDistance) ? 0 : Math.Max(0, _symbol.MinStopLossDistance);
            double rawMinTp = double.IsNaN(_symbol.MinTakeProfitDistance) || double.IsInfinity(_symbol.MinTakeProfitDistance) ? 0 : Math.Max(0, _symbol.MinTakeProfitDistance);

            if (_symbol.MinDistanceType == SymbolMinDistanceType.Pips)
            {
                minSlPrice = rawMinSl * _symbol.PipSize;
                minTpPrice = rawMinTp * _symbol.PipSize;
            }
            else if (_symbol.MinDistanceType == SymbolMinDistanceType.Percentage)
            {
                minSlPrice = entry * (rawMinSl / 100.0);
                minTpPrice = entry * (rawMinTp / 100.0);
            }

            double eps = GetPriceEpsilon();

            if (slDistPrice + eps < minSlPrice)
            {
                reason = string.Format(CultureInfo.InvariantCulture, "SLDistance({0}) < BrokerMinSL({1})", slDistPrice, minSlPrice);
                return false;
            }

            if (tpDistPrice + eps < minTpPrice)
            {
                reason = string.Format(CultureInfo.InvariantCulture, "TPDistance({0}) < BrokerMinTP({1})", tpDistPrice, minTpPrice);
                return false;
            }

            return true;
        }

        private double CalculateVolumeUnits(double entryPrice, double slPrice, out string errorReason)
        {
            errorReason = string.Empty;

            double riskAmount;
            if (RiskSizing == RiskSizingMode.FixedUsd)
            {
                // cTrader risk sizing amounts are denominated in the account's deposit currency.
                // Do not silently treat USD as another currency.
                if (Account == null || Account.Asset == null || !string.Equals(Account.Asset.Name, "USD", StringComparison.OrdinalIgnoreCase))
                {
                    errorReason = "FixedUsdRiskRequiresUsdAccount";
                    return 0;
                }
                if (FixedRiskUsd <= 0 || double.IsNaN(FixedRiskUsd) || double.IsInfinity(FixedRiskUsd))
                {
                    errorReason = "InvalidFixedUsdRisk";
                    return 0;
                }
                riskAmount = FixedRiskUsd;
            }
            else
            {
                if (Account == null)
                {
                    errorReason = "AccountUnavailable";
                    return 0;
                }
                double riskBase = RiskBasedOn == RiskBasis.Equity ? Account.Equity : Account.Balance;
                if (double.IsNaN(riskBase) || double.IsInfinity(riskBase) || riskBase <= 0 ||
                    double.IsNaN(RiskPercent) || double.IsInfinity(RiskPercent) || RiskPercent <= 0)
                {
                    errorReason = "NonPositiveRiskBaseOrPercent";
                    return 0;
                }
                riskAmount = riskBase * (RiskPercent / 100.0);
            }

            if (double.IsNaN(riskAmount) || double.IsInfinity(riskAmount) || riskAmount <= 0)
            {
                errorReason = "InvalidCalculatedRiskAmount";
                return 0;
            }

            if (!IsValidSymbolSpecs() || _symbol.VolumeInUnitsMin <= 0 || _symbol.VolumeInUnitsStep <= 0 ||
                !IsFiniteDouble(_symbol.VolumeInUnitsMin) || !IsFiniteDouble(_symbol.VolumeInUnitsStep))
            {
                errorReason = "InvalidSymbolSpecifications";
                return 0;
            }

            double slDistance = Math.Abs(entryPrice - slPrice);
            double slPips = slDistance / _symbol.PipSize;
            if (double.IsNaN(slPips) || double.IsInfinity(slPips) || slPips <= 0)
            {
                errorReason = "ZeroStopLossDistance";
                return 0;
            }

            // Calculate exact monetary loss per 1 volume unit using TickValue/TickSize and PipValue/PipSize
            double lossPerUnitFromTick = (_symbol.TickValue > 0 && !double.IsNaN(_symbol.TickValue) && !double.IsInfinity(_symbol.TickValue))
                ? (slDistance / _symbol.TickSize) * _symbol.TickValue
                : 0;
            double lossPerUnitFromPip = (_symbol.PipValue > 0 && !double.IsNaN(_symbol.PipValue) && !double.IsInfinity(_symbol.PipValue))
                ? slPips * _symbol.PipValue
                : 0;
            double fallbackLossPerUnit = lossPerUnitFromTick > 0 ? lossPerUnitFromTick : lossPerUnitFromPip;

            // Verify whether even minimum tradable volume exceeds allowed risk
            double minVolRisk = SafeAmountRisked(_symbol.VolumeInUnitsMin, slPips);
            if (minVolRisk <= 0 && fallbackLossPerUnit > 0)
                minVolRisk = fallbackLossPerUnit * _symbol.VolumeInUnitsMin;

            if (minVolRisk <= 0 || double.IsNaN(minVolRisk) || double.IsInfinity(minVolRisk))
            {
                errorReason = "UnableToDetermineMonetaryRiskPerUnit";
                return 0;
            }

            if (minVolRisk > riskAmount * 1.000001)
            {
                errorReason = string.Format(CultureInfo.InvariantCulture, "MinVolumeRisk({0:0.##}) > AllowedRisk({1:0.##})", minVolRisk, riskAmount);
                return 0;
            }

            // Use cTrader's estimated fixed-risk sizing with RoundingMode.Down.
            double candidate = SafeVolumeForFixedRisk(riskAmount, slPips);

            if (candidate <= 0 && fallbackLossPerUnit > 0)
            {
                double rawVolume = riskAmount / fallbackLossPerUnit;
                if (double.IsNaN(rawVolume) || double.IsInfinity(rawVolume) || rawVolume < _symbol.VolumeInUnitsMin)
                {
                    errorReason = "CalculatedRawVolumeBelowMinimum";
                    return 0;
                }
                candidate = _symbol.NormalizeVolumeInUnits(rawVolume, RoundingMode.Down);
            }

            if (IsFiniteDouble(_symbol.VolumeInUnitsMax) && _symbol.VolumeInUnitsMax > 0 && candidate > _symbol.VolumeInUnitsMax)
                candidate = _symbol.NormalizeVolumeInUnits(_symbol.VolumeInUnitsMax, RoundingMode.Down);

            candidate = _symbol.NormalizeVolumeInUnits(candidate, RoundingMode.Down);

            if (double.IsNaN(candidate) || double.IsInfinity(candidate) || candidate < _symbol.VolumeInUnitsMin)
            {
                errorReason = "NormalizedVolumeBelowMinimum";
                return 0;
            }

            // Guarantee rounding never slightly exceeds allowed risk amount
            for (int guard = 0; guard < 5; guard++)
            {
                double estRisk = SafeAmountRisked(candidate, slPips);
                if (estRisk <= 0 && fallbackLossPerUnit > 0)
                    estRisk = candidate * fallbackLossPerUnit;

                if (estRisk <= riskAmount * 1.000001)
                    break;

                double steppedDown = _symbol.NormalizeVolumeInUnits(candidate - _symbol.VolumeInUnitsStep, RoundingMode.Down);
                if (steppedDown < _symbol.VolumeInUnitsMin || Math.Abs(steppedDown - candidate) < 1e-9)
                {
                    errorReason = "SteppedDownVolumeBelowMinimum";
                    return 0;
                }
                candidate = steppedDown;
            }

            double finalEstimatedRisk = SafeAmountRisked(candidate, slPips);
            if (finalEstimatedRisk <= 0 && fallbackLossPerUnit > 0)
                finalEstimatedRisk = candidate * fallbackLossPerUnit;

            if (finalEstimatedRisk <= 0 || !IsFiniteDouble(finalEstimatedRisk))
            {
                errorReason = "UnableToVerifyFinalVolumeRisk";
                return 0;
            }

            if (finalEstimatedRisk > riskAmount * 1.000001)
            {
                errorReason = "FinalVolumeExceedsAllowedRisk";
                return 0;
            }

            return candidate;
        }

        private double SafeAmountRisked(double volumeUnits, double slPips)
        {
            try
            {
                double val = _symbol.AmountRisked(volumeUnits, slPips);
                return (double.IsNaN(val) || double.IsInfinity(val) || val < 0) ? 0 : val;
            }
            catch
            {
                return 0;
            }
        }

        private double SafeVolumeForFixedRisk(double riskAmount, double slPips)
        {
            try
            {
                double val = _symbol.VolumeForFixedRisk(riskAmount, slPips, RoundingMode.Down);
                return (double.IsNaN(val) || double.IsInfinity(val) || val < 0) ? 0 : val;
            }
            catch
            {
                return 0;
            }
        }

        private void EvaluateConfigurableRCancellations(DateTime currentUtc)
        {
            if (!IsValidMarketQuote())
                return;

            double eps = GetPriceEpsilon();

            foreach (var setup in _setups.ToList())
            {
                if (setup.State != SetupState.PendingOrderPlaced && setup.State != SetupState.PendingOrderReplaced)
                    continue;

                if (setup.LastGoldenFvg == null || setup.PendingOrderId <= 0)
                {
                    // A pending state without valid configured-R metadata is not safely monitorable.
                    var untrackableOrder = PendingOrders.FirstOrDefault(o =>
                        o != null &&
                        string.Equals(o.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                        o.Label == _effectiveLabel &&
                        (o.Id == setup.PendingOrderId ||
                         (!string.IsNullOrEmpty(setup.OrderComment) && o.Comment == setup.OrderComment)));

                    if (untrackableOrder != null)
                    {
                        if (RunningMode == RunningMode.RealTime && setup.ConsecutiveCancelFailures > 0)
                        {
                            double backoffSeconds = Math.Min(15.0, 2.0 * setup.ConsecutiveCancelFailures);
                            if ((currentUtc - setup.LastCancelAttemptUtc).TotalSeconds < backoffSeconds)
                                continue;
                        }

                        setup.LastCancelAttemptUtc = currentUtc;
                        MarkSelfCancelAttempt(untrackableOrder.Id);
                        TradeResult untrackableCancelResult = CancelPendingOrder(untrackableOrder);
                        if (untrackableCancelResult == null || !untrackableCancelResult.IsSuccessful)
                            setup.ConsecutiveCancelFailures++;
                        else
                            setup.ConsecutiveCancelFailures = 0;
                    }

                    if (TryReconcileMissingPendingOrder(setup))
                        continue;

                    if (untrackableOrder == null || PendingOrders.FirstOrDefault(o => o != null && o.Id == untrackableOrder.Id) == null)
                    {
                        setup.PendingOrderId = 0;
                        setup.State = SetupState.SetupExpired;
                        setup.OrderStatus = "ExpiredInvalidPendingTracking";
                        setup.InvalidationReason = "MissingGoldenFvgOrPendingOrderId";
                        UpdateSetupStatusVisual(setup);
                        RecordSetupCsvIfFinal(setup);
                    }
                    continue;
                }

                var pendingOrder = PendingOrders.FirstOrDefault(o =>
                    o != null && o.Id == setup.PendingOrderId &&
                    string.Equals(o.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                    o.Label == _effectiveLabel);

                if (pendingOrder == null)
                {
                    if (TryReconcileMissingPendingOrder(setup))
                        continue;

                    setup.PendingOrderId = 0;
                    setup.ConsecutiveCancelFailures = 0;
                    setup.State = SetupState.SetupExpired;
                    setup.OrderStatus = "ExpiredPendingOrderMissing";
                    setup.InvalidationReason = "PendingOrderMissingDuringMonitoring";
                    UpdateSetupStatusVisual(setup);
                    RecordSetupCsvIfFinal(setup);

                    if (RunningMode == RunningMode.RealTime)
                        SaveStateToLocalStorage(flushNow: true);
                    continue;
                }

                // Section 12: Buy uses Bid >= configured R (price moved up to configured R before filling Buy Limit)
                // Sell uses Ask <= configured R (price moved down to configured R before filling Sell Limit)
                bool reachedConfiguredR = setup.Direction == TradeType.Buy
                    ? _symbol.Bid >= setup.LastGoldenFvg.OneRPrice - eps
                    : _symbol.Ask <= setup.LastGoldenFvg.OneRPrice + eps;

                if (!reachedConfiguredR)
                    continue;

                // In RealTime (Demo/Live), throttle retries after a failed cancel so broker rate limits are never triggered
                if (RunningMode == RunningMode.RealTime && setup.ConsecutiveCancelFailures > 0)
                {
                    double backoffSeconds = Math.Min(15.0, 2.0 * setup.ConsecutiveCancelFailures);
                    if ((currentUtc - setup.LastCancelAttemptUtc).TotalSeconds < backoffSeconds)
                        continue;
                }

                setup.LastCancelAttemptUtc = currentUtc;
                MarkSelfCancelAttempt(pendingOrder.Id);
                var cancelResult = CancelPendingOrder(pendingOrder);
                if (cancelResult == null || !cancelResult.IsSuccessful)
                {
                    // Re-check if the order filled or closed simultaneously on the broker.
                    if (TryReconcileMissingPendingOrder(setup))
                        continue;

                    setup.ConsecutiveCancelFailures++;
                    string errText = (cancelResult != null && cancelResult.Error.HasValue) ? cancelResult.Error.Value.ToString() : "NullResult";

                    // If broker confirms the pending order no longer exists, clean up stale tracking ID
                    if (cancelResult != null && cancelResult.Error == ErrorCode.EntityNotFound &&
                        PendingOrders.FirstOrDefault(o => o != null && o.Id == setup.PendingOrderId) == null)
                    {
                        setup.PendingOrderId = 0;
                        setup.State = SetupState.PendingOrderCancelledAt1R;
                        setup.OrderStatus = "CancelledAtConfiguredR_NotFound";
                        setup.InvalidationReason = "PendingOrderNotFoundAtConfiguredR";
                        UpdateSetupStatusVisual(setup);
                        RecordSetupCsvIfFinal(setup);
                        continue;
                    }

                    if (EnableDetailedLogs && (setup.ConsecutiveCancelFailures <= 3 || setup.ConsecutiveCancelFailures % 10 == 0))
                        Print("ERROR cancelling pending order {0} at configured R for SetupId={1}: {2} (attempt {3})",
                            pendingOrder.Id, setup.Id, errText, setup.ConsecutiveCancelFailures);
                    continue;
                }

                setup.PendingOrderId = 0;
                setup.ConsecutiveCancelFailures = 0;
                setup.State = SetupState.PendingOrderCancelledAt1R;
                setup.OrderStatus = "CancelledAtConfiguredR";
                setup.InvalidationReason = string.Format(CultureInfo.InvariantCulture, "ReachedConfiguredR({0})BeforeFill_NY={1:HH:mm:ss}",
                    FormatPrice(setup.LastGoldenFvg.OneRPrice), ConvertUtcToNy(currentUtc));

                if (EnableDetailedLogs)
                {
                    Print("Pending Order Cancelled at configured R | SetupId={0} | OrderId={1} | R={2} | Bid={3} | Ask={4}",
                        setup.Id, pendingOrder.Id, FormatPrice(setup.LastGoldenFvg.OneRPrice), FormatPrice(_symbol.Bid), FormatPrice(_symbol.Ask));
                }

                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);

                if (RunningMode == RunningMode.RealTime)
                    SaveStateToLocalStorage(flushNow: true);
            }
        }

        private void MarkSelfCancelAttempt(long orderId)
        {
            if (orderId <= 0)
                return;

            // Bounded memory while preserving the current ID for the synchronous
            // PendingOrders.Cancelled event fired inside CancelPendingOrder.
            if (_selfCancelOrderIds.Count >= 1000)
                _selfCancelOrderIds.Clear();
            _selfCancelOrderIds.Add(orderId);
        }

        private bool CancelAllBotPendingOrders(string reason, SetupState targetState)
        {
            if (_isCancellingAllBotOrders)
                return false;

            _isCancellingAllBotOrders = true;
            try
            {
                var botOrders = PendingOrders
                    .Where(o => o != null &&
                                string.Equals(o.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                                o.Label == _effectiveLabel)
                    .ToList();

                bool allCancelled = true;

                foreach (var order in botOrders)
                {
                    var setup = _setups.FirstOrDefault(s =>
                        s.PendingOrderId == order.Id ||
                        (!string.IsNullOrEmpty(s.OrderComment) && s.OrderComment == order.Comment));

                    MarkSelfCancelAttempt(order.Id);
                    TradeResult res = null;
                    try
                    {
                        res = CancelPendingOrder(order);
                    }
                    catch (Exception ex)
                    {
                        if (EnableDetailedLogs)
                            Print("WARNING: Exception cancelling pending order {0} during {1}: {2}", order.Id, reason, ex.Message);
                    }

                    bool orderGone = PendingOrders.FirstOrDefault(o => o != null && o.Id == order.Id) == null;
                    bool cancelConfirmed = orderGone &&
                        ((res != null && res.IsSuccessful) ||
                         (res != null && res.Error == ErrorCode.EntityNotFound));

                    // A fill/close can win the race with cancellation. Reconcile before expiring.
                    if (setup != null && (cancelConfirmed || orderGone) && TryReconcileMissingPendingOrder(setup))
                        continue;

                    if (cancelConfirmed)
                    {
                        if (setup != null)
                        {
                            setup.PendingOrderId = 0;
                            setup.ConsecutiveCancelFailures = 0;
                            if (!IsPreEntryTerminalState(setup.State) &&
                                setup.State != SetupState.PositionOpened &&
                                setup.State != SetupState.SetupCompleted)
                            {
                                setup.State = targetState;
                                setup.OrderStatus = "Cancelled_" + reason;
                                setup.InvalidationReason = reason;
                                UpdateSetupStatusVisual(setup);
                                RecordSetupCsvIfFinal(setup);
                            }
                        }
                        continue;
                    }

                    // Check if the order filled or closed right as we tried to cancel.
                    if (setup != null && TryReconcileMissingPendingOrder(setup))
                        continue;

                    if (PendingOrders.Any(o => o != null && o.Id == order.Id))
                    {
                        allCancelled = false;
                        if (EnableDetailedLogs)
                            Print("WARNING: CancelAllBotPendingOrders failed for OrderId={0} ({1}): {2}",
                                order.Id, reason, (res != null && res.Error.HasValue) ? res.Error.Value.ToString() : "Unknown");
                    }
                    else
                    {
                        // The order disappeared without confirmed cancellation or fill/close
                        // evidence. Retain tracking and block rollover/cleanup for one more pass.
                        allCancelled = false;
                        if (EnableDetailedLogs)
                            Print("WARNING: Pending order {0} disappeared during {1} without confirmed cancellation or fill history; tracking retained.", order.Id, reason);
                    }
                }

                return allCancelled;
            }
            finally
            {
                _isCancellingAllBotOrders = false;
            }
        }

        #endregion

        #region Broker Event Handlers

        private void OnPendingOrdersFilled(PendingOrderFilledEventArgs args)
        {
            // Reconcile normally first, then enforce close-all even if that reconciliation
            // throws, because a race fill must not remain open during the flatten window.
            bool shouldRecheckCloseAll = false;
            try
            {
                if (args?.PendingOrder == null || args.Position == null || _symbol == null)
                    return;

                shouldRecheckCloseAll = IsCloseAllBlockingTrading(ConvertUtcToNy(NormalizeUtc(Server.TimeInUtc)));
                if (!string.Equals(args.PendingOrder.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) ||
                    args.PendingOrder.Label != _effectiveLabel)
                    return;

                // Ensure trading day rollover is synchronized even if a fill arrives before the first tick/bar of the new NY day.
                // EntryTime is UTC; EnsureCurrentTradingDay expects New York local time.
                EnsureCurrentTradingDay(ConvertUtcToNy(NormalizeUtc(args.Position.EntryTime)));

                var setup = _setups.FirstOrDefault(s =>
                    s.PendingOrderId == args.PendingOrder.Id ||
                    (!string.IsNullOrEmpty(s.OrderComment) && s.OrderComment == args.PendingOrder.Comment));

                if (setup != null)
                {
                    HandleSetupPositionOpened(setup, args.Position);
                }
                else
                {
                    // A recovered/orphaned order can still fill. It has no Golden FVG metadata,
                    // but it must never be left without valid broker-side protection.
                    _orphanPendingOrderIds.Remove(args.PendingOrder.Id);
                    EnsurePositionProtection(null, args.Position);

                    // Fallback count even if external/unknown comment with our exact label filled
                    CountOpenedPositionForCurrentSession(args.Position);
                    if (_dailyTradesCount >= GetEffectiveMaxDailyTrades())
                        CancelAllBotPendingOrders("MaximumDailyTradesReached", SetupState.SetupExpired);
                }

                if (RunningMode == RunningMode.RealTime)
                    SaveStateToLocalStorage(flushNow: true);
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("OnPendingOrdersFilled warning (cBot remains active): {0}", ex.Message);
            }
            finally
            {
                if (_isClosingAllAccountTrades || shouldRecheckCloseAll)
                {
                    DateTime nowUtc = NormalizeUtc(Server.TimeInUtc);
                    try { CheckCloseAllAtNewYorkTime(nowUtc, ConvertUtcToNy(nowUtc)); } catch { }
                }
            }
        }

        private void OnPositionsOpened(PositionOpenedEventArgs args)
        {
            // A fill can race the scheduled flatten or another bot's placement. Reconcile
            // it through the normal protection/accounting path first, then re-enforce the
            // account-wide halt in a finally block so a failed normal handler cannot leave
            // the new position alive during the close-all window.
            bool shouldRecheckCloseAll = false;
            try
            {
                if (args?.Position == null || _symbol == null)
                    return;

                shouldRecheckCloseAll = IsCloseAllBlockingTrading(ConvertUtcToNy(NormalizeUtc(Server.TimeInUtc)));
                Position position = args.Position;
                if (!string.Equals(position.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) ||
                    position.Label != _effectiveLabel)
                    return;

                EnsureCurrentTradingDay(ConvertUtcToNy(NormalizeUtc(position.EntryTime)));

                M7Setup setup = _setups.FirstOrDefault(s =>
                    s.PositionId == position.Id ||
                    (!string.IsNullOrEmpty(s.OrderComment) && s.OrderComment == position.Comment));

                if (setup != null)
                {
                    HandleSetupPositionOpened(setup, position);
                }
                else
                {
                    EnsurePositionProtection(null, position);
                    CountOpenedPositionForCurrentSession(position);
                    if (_dailyTradesCount >= GetEffectiveMaxDailyTrades())
                        CancelAllBotPendingOrders("MaximumDailyTradesReached", SetupState.SetupExpired);
                }

                if (RunningMode == RunningMode.RealTime)
                    SaveStateToLocalStorage(flushNow: true);
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("OnPositionsOpened warning (cBot remains active): {0}", ex.Message);
            }
            finally
            {
                if (_isClosingAllAccountTrades || shouldRecheckCloseAll)
                {
                    DateTime nowUtc = NormalizeUtc(Server.TimeInUtc);
                    try { CheckCloseAllAtNewYorkTime(nowUtc, ConvertUtcToNy(nowUtc)); } catch { }
                }
            }
        }

        private void HandleSetupPositionOpened(M7Setup setup, Position position)
        {
            if (setup == null || position == null)
                return;

            if (setup.State == SetupState.PositionOpened && setup.PositionId == position.Id)
            {
                EnsurePositionProtection(setup, position);
                return;
            }

            if (setup.State == SetupState.SetupCompleted)
                return;

            if (setup.State == SetupState.PositionOpened && setup.PositionId != position.Id)
            {
                // A partially filled pending order can produce more than one position. Never
                // overwrite the first position's tracking; protect and count the extra one.
                EnsurePositionProtection(null, position);
                CountOpenedPositionForCurrentSession(position);
                if (_dailyTradesCount >= GetEffectiveMaxDailyTrades())
                    CancelAllBotPendingOrders("MaximumDailyTradesReached", SetupState.SetupExpired);
                return;
            }

            long previousPendingOrderId = setup.PendingOrderId;
            setup.PendingOrderId = 0;
            setup.ConsecutiveCancelFailures = 0;
            setup.PositionId = position.Id;
            if (IsFiniteDouble(position.VolumeInUnits) && position.VolumeInUnits > 0)
                setup.VolumeUnits = position.VolumeInUnits;
            setup.State = SetupState.PositionOpened;
            setup.OrderStatus = "PositionOpened";

            CountOpenedPositionForCurrentSession(position);

            int maxDaily = GetEffectiveMaxDailyTrades();

            if (EnableDetailedLogs)
            {
                Print("Position Opened | SetupId={0} | PositionId={1} | Entry={2} | SL={3} | TP={4} | Vol={5} | DailyTrades={6}/{7}",
                    setup.Id,
                    position.Id,
                    FormatPrice(position.EntryPrice),
                    position.StopLoss.HasValue ? FormatPrice(position.StopLoss.Value) : "None",
                    position.TakeProfit.HasValue ? FormatPrice(position.TakeProfit.Value) : "None",
                    position.VolumeInUnits,
                    _dailyTradesCount,
                    maxDaily);
            }

            // If the broker reports a remaining quantity after this fill, cancel it rather
            // than allowing an untracked second fill. Failed cancellation is retried as an orphan.
            if (previousPendingOrderId > 0)
            {
                PendingOrder remainder = PendingOrders.FirstOrDefault(o =>
                    o != null && o.Id == previousPendingOrderId &&
                    string.Equals(o.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                    o.Label == _effectiveLabel);
                if (remainder != null)
                {
                    _orphanPendingOrderIds.Add(remainder.Id);
                    try
                    {
                        MarkSelfCancelAttempt(remainder.Id);
                        TradeResult remainderCancel = CancelPendingOrder(remainder);
                        if ((remainderCancel != null && remainderCancel.IsSuccessful) ||
                            PendingOrders.FirstOrDefault(o => o != null && o.Id == remainder.Id) == null)
                        {
                            _orphanPendingOrderIds.Remove(remainder.Id);
                        }
                    }
                    catch (Exception ex)
                    {
                        if (EnableDetailedLogs)
                            Print("WARNING: Failed to cancel remaining quantity of OrderId={0}: {1}. Retry scheduled.", remainder.Id, ex.Message);
                    }
                }
            }

            EnsurePositionProtection(setup, position);
            UpdateSetupStatusVisual(setup);

            if (_dailyTradesCount >= maxDaily)
            {
                if (EnableDetailedLogs)
                    Print("Maximum Daily Trades ({0}) Reached. Cancelling other unfilled bot pending orders.", maxDaily);

                CancelAllBotPendingOrders("MaximumDailyTradesReached", SetupState.SetupExpired);
            }
        }

        private void OnPendingOrdersCancelled(PendingOrderCancelledEventArgs args)
        {
            try
            {
                if (args?.PendingOrder == null || _symbol == null)
                    return;

                if (!string.Equals(args.PendingOrder.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) ||
                    args.PendingOrder.Label != _effectiveLabel)
                    return;

                // Orders this bot cancelled itself must not be processed as external cancels:
                // the event fires during the CancelPendingOrder call, before the caller's own
                // state transition runs, so handling it here would burn the CSV record with
                // "ExternalOrderCancel" before the true final status is written.
                if (_selfCancelOrderIds.Contains(args.PendingOrder.Id))
                    return;

                var setup = _setups.FirstOrDefault(s =>
                    s.PendingOrderId == args.PendingOrder.Id ||
                    (!string.IsNullOrEmpty(s.OrderComment) && s.OrderComment == args.PendingOrder.Comment));

                if (setup == null)
                    return;

                // Ignore if our own code already transitioned this setup (replacement, configured-R cancel, EOD, max trades)
                if (setup.PendingOrderId == 0 ||
                    IsPreEntryTerminalState(setup.State) ||
                    setup.State == SetupState.PositionOpened ||
                    setup.State == SetupState.SetupCompleted)
                    return;

                setup.PendingOrderId = 0;
                setup.ConsecutiveCancelFailures = 0;
                setup.State = SetupState.SetupExpired;
                setup.OrderStatus = "Cancelled_" + args.Reason;
                setup.InvalidationReason = "ExternalOrderCancel:" + args.Reason;

                if (EnableDetailedLogs)
                    Print("Pending Order Cancelled Externally | SetupId={0} | OrderId={1} | Reason={2}", setup.Id, args.PendingOrder.Id, args.Reason);

                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);

                if (RunningMode == RunningMode.RealTime)
                    SaveStateToLocalStorage(flushNow: true);
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("OnPendingOrdersCancelled warning (cBot remains active): {0}", ex.Message);
            }
        }

        private void OnPositionsClosed(PositionClosedEventArgs args)
        {
            // Reconcile the closed position first; completion still requires a fresh clean
            // account snapshot and successful local bookkeeping in the finally block.
            try
            {
                if (args?.Position == null || _symbol == null)
                    return;

                if (!string.Equals(args.Position.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) ||
                    args.Position.Label != _effectiveLabel)
                    return;

                var setup = _setups.FirstOrDefault(s =>
                    s.PositionId == args.Position.Id ||
                    (!string.IsNullOrEmpty(s.OrderComment) && s.OrderComment == args.Position.Comment));

                if (setup == null)
                    return;

                // Guard against partial closes: only finalize setup/CSV once the position is completely closed
                bool stillPartiallyOpen = Positions.Any(p => p != null && p.Id == args.Position.Id);
                if (stillPartiallyOpen)
                {
                    if (EnableDetailedLogs)
                        Print("Partial Position Close Observed | SetupId={0} | PositionId={1} | Waiting for full close before finalizing setup.",
                            setup.Id, args.Position.Id);
                    return;
                }

                _positionsRequiringProtection.Remove(args.Position.Id);
                HistoricalTrade[] finalTrades = FindClosedTradesForSetup(setup);
                if (finalTrades.Length > 0 && !CompleteSetupFromClosedTrades(setup, finalTrades, "Closed_" + args.Reason))
                {
                    if (EnableDetailedLogs)
                        Print("WARNING: PositionClosed event for PositionId={0} lacks sufficient closed-volume history; setup retained for reconciliation.", args.Position.Id);
                    return;
                }
                else if (finalTrades.Length == 0)
                {
                    // The event itself proves the final close even when History has not caught up.
                    // Volume must remain a finite positive value before acknowledging completion.
                    if (!IsFiniteDouble(setup.VolumeUnits) || setup.VolumeUnits <= 0)
                    {
                        setup.State = SetupState.PositionOpened;
                        setup.PositionId = args.Position.Id;
                        return;
                    }
                }

                setup.State = SetupState.SetupCompleted;
                setup.OrderStatus = "Closed_" + args.Reason;

                double netProfit = args.Position.NetProfit;
                double pips = args.Position.Pips;
                var histTrades = History.Where(t => t != null && t.PositionId == args.Position.Id).ToArray();
                if (histTrades.Length > 0)
                {
                    netProfit = histTrades.Sum(t => t.NetProfit);
                    double totalClosedVol = histTrades.Sum(t => t.VolumeInUnits);
                    pips = totalClosedVol > 0
                        ? histTrades.Sum(t => t.Pips * t.VolumeInUnits) / totalClosedVol
                        : histTrades.Average(t => t.Pips);
                }

                string outcome = netProfit > 0 ? "Win" : (netProfit < 0 ? "Loss" : "Breakeven");
                setup.TradeResult = string.Format(CultureInfo.InvariantCulture, "{0} ({1:0.##} {2} | {3:0.##} pips)",
                    outcome, netProfit, GetAccountAssetName(), pips);

                if (EnableDetailedLogs)
                {
                    Print("Setup Completed | SetupId={0} | PositionId={1} | Reason={2} | Result={3}",
                        setup.Id, args.Position.Id, args.Reason, setup.TradeResult);
                }

                UpdateSetupStatusVisual(setup);
                RecordSetupCsvIfFinal(setup);

                if (RunningMode == RunningMode.RealTime)
                    SaveStateToLocalStorage(flushNow: true);
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("OnPositionsClosed warning (cBot remains active): {0}", ex.Message);
            }
            finally
            {
                if (_isClosingAllAccountTrades || IsCloseAllBlockingTrading(ConvertUtcToNy(NormalizeUtc(Server.TimeInUtc))))
                {
                    DateTime nowUtc = NormalizeUtc(Server.TimeInUtc);
                    try { CheckCloseAllAtNewYorkTime(nowUtc, ConvertUtcToNy(nowUtc)); } catch { }
                }
            }
        }

        private void CountOpenedPositionForCurrentSession(Position position)
        {
            if (position == null)
                return;

            DateTime entryNy = ConvertUtcToNy(NormalizeUtc(position.EntryTime));
            if (GetTradingSessionDateNy(entryNy) == _currentTradingDateNy &&
                _countedPositionIdsToday.Add(position.Id))
            {
                _dailyTradesCount++;
            }
        }

        private Position FindPositionForSetup(M7Setup setup)
        {
            if (setup.PositionId > 0)
            {
                var byId = Positions.FirstOrDefault(p => p.Id == setup.PositionId);
                if (byId != null)
                    return byId;
            }

            if (!string.IsNullOrEmpty(setup.OrderComment))
            {
                return Positions.FirstOrDefault(p =>
                    p != null &&
                    string.Equals(p.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                    p.Label == _effectiveLabel &&
                    p.Comment == setup.OrderComment);
            }

            return null;
        }

        private static bool IsPendingState(SetupState state)
        {
            return state == SetupState.PendingOrderPlaced || state == SetupState.PendingOrderReplaced;
        }

        private bool HasLiveOrUnresolvedBotOrders()
        {
            if (_orphanPendingOrderIds.Count > 0)
                return true;

            if (_setups.Any(s => s.PendingOrderId > 0 || IsPendingState(s.State)))
                return true;

            if (_setups.Any(s => s.State == SetupState.PositionOpened && s.PositionId > 0))
                return true;

            return PendingOrders.Any(o =>
                o != null &&
                string.Equals(o.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                o.Label == _effectiveLabel);
        }

        private HistoricalTrade[] FindClosedTradesForSetup(M7Setup setup)
        {
            if (setup == null || _symbol == null)
                return new HistoricalTrade[0];

            IEnumerable<HistoricalTrade> query = History.Where(t =>
                t != null &&
                string.Equals(t.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                t.Label == _effectiveLabel);

            if (setup.PositionId > 0)
                return query.Where(t => t.PositionId == setup.PositionId).ToArray();

            if (!string.IsNullOrEmpty(setup.OrderComment))
                return query.Where(t => t.Comment == setup.OrderComment).ToArray();

            return new HistoricalTrade[0];
        }

        private bool CompleteSetupFromClosedTrades(M7Setup setup, HistoricalTrade[] trades, string orderStatus)
        {
            if (setup == null || trades == null || trades.Length == 0)
                return false;

            double closedVolume = trades.Sum(t => t.VolumeInUnits);
            double volumeTolerance = Math.Max(1e-9, setup.VolumeUnits * 1e-6);
            if (setup.VolumeUnits <= 0 || closedVolume + volumeTolerance < setup.VolumeUnits)
            {
                // Historical rows can represent partial closes. They are not proof that the
                // position is flat, so keep protection/reconciliation tracking alive.
                if (EnableDetailedLogs)
                    Print("Incomplete close history detected for SetupId={0} | ClosedVolume={1} | ExpectedVolume={2}; tracking retained.",
                        setup.Id, closedVolume, setup.VolumeUnits);
                return false;
            }

            setup.PendingOrderId = 0;
            setup.PositionId = trades[0].PositionId;
            _positionsRequiringProtection.Remove(setup.PositionId);
            setup.State = SetupState.SetupCompleted;
            setup.OrderStatus = orderStatus;

            double netProfit = trades.Sum(t => t.NetProfit);
            double pips = ComputeWeightedClosedPips(trades);
            setup.TradeResult = string.Format(CultureInfo.InvariantCulture, "{0} ({1:0.##} {2} | {3:0.##} pips)",
                netProfit > 0 ? "Win" : (netProfit < 0 ? "Loss" : "Breakeven"),
                netProfit, GetAccountAssetName(), pips);

            UpdateSetupStatusVisual(setup);
            RecordSetupCsvIfFinal(setup);
            return true;
        }

        private bool TryReconcileMissingPendingOrder(M7Setup setup)
        {
            if (setup == null || !IsPendingState(setup.State))
                return false;

            Position openPosition = FindPositionForSetup(setup);
            if (openPosition != null)
            {
                HandleSetupPositionOpened(setup, openPosition);
                return true;
            }

            HistoricalTrade[] closedTrades = FindClosedTradesForSetup(setup);
            if (closedTrades.Length > 0)
                return CompleteSetupFromClosedTrades(setup, closedTrades, "Closed_Reconciled");

            return false;
        }

        private bool EnsurePositionProtection(M7Setup setup, Position position)
        {
            if (position == null)
                return true;

            bool isBuy = position.TradeType == TradeType.Buy;
            double entry = position.EntryPrice;
            GoldenFvgInfo expected = setup != null ? setup.LastGoldenFvg : null;
            double protectionTolerance = _symbol != null
                ? Math.Max(_symbol.TickSize * 2.0, Math.Abs(entry) * 1e-10)
                : Math.Abs(entry) * 1e-10;

            bool slValid = position.StopLoss.HasValue &&
                           IsFiniteDouble(position.StopLoss.Value) && position.StopLoss.Value > 0 &&
                           (isBuy ? position.StopLoss.Value < entry : position.StopLoss.Value > entry) &&
                           (expected == null || Math.Abs(position.StopLoss.Value - expected.StopLossPrice) <= protectionTolerance);
            bool tpValid = position.TakeProfit.HasValue &&
                           IsFiniteDouble(position.TakeProfit.Value) && position.TakeProfit.Value > 0 &&
                           (isBuy ? position.TakeProfit.Value > entry : position.TakeProfit.Value < entry) &&
                           (expected == null || Math.Abs(position.TakeProfit.Value - expected.TakeProfitPrice) <= protectionTolerance);

            if (slValid && tpValid)
            {
                _positionsRequiringProtection.Remove(position.Id);
                return true;
            }

            _positionsRequiringProtection.Add(position.Id);
            if (expected == null)
            {
                if (EnableDetailedLogs)
                    Print("CRITICAL: Position {0} has invalid/missing SL or TP and no recoverable Golden FVG protection. Closing it.", position.Id);

                try
                {
                    TradeResult closeResult = ClosePosition(position);
                    bool closed = closeResult != null && closeResult.IsSuccessful;
                    if (closed)
                        _positionsRequiringProtection.Remove(position.Id);
                    return closed;
                }
                catch (Exception ex)
                {
                    if (EnableDetailedLogs)
                        Print("CRITICAL: Failed to close unprotected Position {0}: {1}", position.Id, ex.Message);
                    return false;
                }
            }

            double? stopLoss = slValid ? position.StopLoss : expected.StopLossPrice;
            double? takeProfit = tpValid ? position.TakeProfit : expected.TakeProfitPrice;

            try
            {
                TradeResult modifyResult = ModifyPosition(position, stopLoss, takeProfit, ProtectionType.Absolute);
                if (modifyResult != null && modifyResult.IsSuccessful)
                {
                    _positionsRequiringProtection.Remove(position.Id);
                    if (EnableDetailedLogs)
                        Print("Position protection repaired | PositionId={0} | SL={1} | TP={2}",
                            position.Id, FormatPrice(stopLoss.Value), FormatPrice(takeProfit.Value));
                    return true;
                }

                string error = modifyResult != null && modifyResult.Error.HasValue
                    ? modifyResult.Error.Value.ToString()
                    : "Unknown";

                if (EnableDetailedLogs)
                    Print("CRITICAL: Failed to repair protection for Position {0}: {1}. Closing position.", position.Id, error);
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("CRITICAL: Exception repairing protection for Position {0}: {1}. Closing position.", position.Id, ex.Message);
            }

            try
            {
                TradeResult emergencyClose = ClosePosition(position);
                bool closed = emergencyClose != null && emergencyClose.IsSuccessful;
                if (closed)
                    _positionsRequiringProtection.Remove(position.Id);
                return closed;
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("CRITICAL: Failed to emergency-close Position {0}: {1}", position.Id, ex.Message);
                return false;
            }
        }

        private void RetryPositionProtectionGuards(DateTime currentUtc)
        {
            if (_positionsRequiringProtection.Count == 0)
                return;

            if (RunningMode == RunningMode.RealTime &&
                (currentUtc - _lastProtectionRetryUtc).TotalSeconds < 5.0)
                return;

            _lastProtectionRetryUtc = currentUtc;

            // Re-verify every open bot position periodically, not only positions that were
            // already known to be invalid. This catches SL/TP removed or altered later.
            HashSet<long> positionIds = new HashSet<long>(_positionsRequiringProtection);
            foreach (Position openPosition in Positions)
            {
                if (openPosition != null &&
                    string.Equals(openPosition.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                    openPosition.Label == _effectiveLabel)
                {
                    positionIds.Add(openPosition.Id);
                }
            }

            foreach (long positionId in positionIds)
            {
                Position position = Positions.FirstOrDefault(p => p != null && p.Id == positionId);
                if (position == null)
                {
                    // Do not forget a position merely because one broker snapshot omitted it.
                    // If it closed while we were offline, closed-history reconciliation below
                    // will clear the tracking; otherwise keep retrying.
                    M7Setup missingSetup = _setups.FirstOrDefault(s => s.PositionId == positionId);
                    if (missingSetup != null)
                    {
                        HistoricalTrade[] closedTrades = FindClosedTradesForSetup(missingSetup);
                        if (closedTrades.Length > 0 &&
                            CompleteSetupFromClosedTrades(missingSetup, closedTrades, "Closed_Reconciled"))
                        {
                            _positionsRequiringProtection.Remove(positionId);
                        }
                    }
                    continue;
                }

                M7Setup setup = _setups.FirstOrDefault(s =>
                    s.PositionId == positionId ||
                    (!string.IsNullOrEmpty(s.OrderComment) && s.OrderComment == position.Comment));

                EnsurePositionProtection(setup, position);
            }
        }

        private bool ValidateSubmittedPendingOrder(PendingOrder order, M7Setup setup, GoldenFvgInfo gfvg, double expectedVolume, out string reason)
        {
            reason = string.Empty;

            if (order == null)
            {
                reason = "NullPendingOrderAfterSuccessfulPlacement";
                return false;
            }

            if (setup == null || gfvg == null || _symbol == null)
            {
                reason = "MissingValidationContext";
                return false;
            }

            if (!string.Equals(order.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) ||
                order.Label != _effectiveLabel ||
                order.TradeType != setup.Direction)
            {
                reason = "PendingOrderIdentityMismatch";
                return false;
            }

            double priceTolerance = Math.Max(_symbol.TickSize * 2.0, Math.Abs(gfvg.EntryPrice) * 1e-10);
            if (!IsFiniteDouble(order.TargetPrice) || Math.Abs(order.TargetPrice - gfvg.EntryPrice) > priceTolerance)
            {
                reason = "PendingOrderTargetPriceMismatch";
                return false;
            }

            double volumeTolerance = Math.Max(_symbol.VolumeInUnitsStep * 0.1, 1e-9);
            if (!IsFiniteDouble(order.VolumeInUnits) || Math.Abs(order.VolumeInUnits - expectedVolume) > volumeTolerance)
            {
                reason = "PendingOrderVolumeMismatch";
                return false;
            }

            double expectedSlPips = Math.Abs(gfvg.EntryPrice - gfvg.StopLossPrice) / _symbol.PipSize;
            double expectedTpPips = Math.Abs(gfvg.TakeProfitPrice - gfvg.EntryPrice) / _symbol.PipSize;

            bool slValid;
            if (order.StopLoss.HasValue)
            {
                slValid = IsFiniteDouble(order.StopLoss.Value) && order.StopLoss.Value > 0 &&
                          Math.Abs(order.StopLoss.Value - gfvg.StopLossPrice) <= priceTolerance;
            }
            else
            {
                slValid = order.StopLossPips.HasValue && IsFiniteDouble(order.StopLossPips.Value) &&
                          order.StopLossPips.Value > 0 && Math.Abs(order.StopLossPips.Value - expectedSlPips) <= 0.01;
            }

            bool tpValid;
            if (order.TakeProfit.HasValue)
            {
                tpValid = IsFiniteDouble(order.TakeProfit.Value) && order.TakeProfit.Value > 0 &&
                          Math.Abs(order.TakeProfit.Value - gfvg.TakeProfitPrice) <= priceTolerance;
            }
            else
            {
                tpValid = order.TakeProfitPips.HasValue && IsFiniteDouble(order.TakeProfitPips.Value) &&
                          order.TakeProfitPips.Value > 0 && Math.Abs(order.TakeProfitPips.Value - expectedTpPips) <= 0.01;
            }

            if (!slValid || !tpValid)
            {
                reason = string.Format(CultureInfo.InvariantCulture,
                    "PendingOrderProtectionMismatch(SL={0},TP={1})", slValid, tpValid);
                return false;
            }

            return true;
        }

        private int CountBrokerTradesForNyDate(DateTime nyDate)
        {
            _countedPositionIdsToday.Clear();

            foreach (var pos in Positions)
            {
                if (pos == null || !string.Equals(pos.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) || pos.Label != _effectiveLabel)
                    continue;

                DateTime entryNy = ConvertUtcToNy(NormalizeUtc(pos.EntryTime));
                if (GetTradingSessionDateNy(entryNy) == nyDate)
                    _countedPositionIdsToday.Add(pos.Id);
            }

            foreach (var trade in History)
            {
                if (trade == null || !string.Equals(trade.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) || trade.Label != _effectiveLabel)
                    continue;

                DateTime entryNy = ConvertUtcToNy(NormalizeUtc(trade.EntryTime));
                if (GetTradingSessionDateNy(entryNy) == nyDate)
                    _countedPositionIdsToday.Add(trade.PositionId);
            }

            return _countedPositionIdsToday.Count;
        }

        #endregion

        #region Chart Drawings (Sections 16 & 17)

        private bool CanDrawOnChart()
        {
            if (!EnableChartDrawings || Chart == null)
                return false;

            if (RunningMode == RunningMode.Optimization || RunningMode == RunningMode.SilentBacktesting)
                return false;

            if (!_symbol.Name.Equals(Symbol.Name, StringComparison.OrdinalIgnoreCase))
            {
                if (!_differentSymbolChartWarningLogged)
                {
                    _differentSymbolChartWarningLogged = true;
                    Print("NOTE: Chart drawings skipped because TradingSymbol ({0}) differs from attached Chart Symbol ({1}).", _symbol.Name, Symbol.Name);
                }
                return false;
            }

            return true;
        }

        private string MakeObjectName(M7Setup setup, string suffix)
        {
            string name = string.Format(CultureInfo.InvariantCulture, "M7GF_{0}_{1}_{2:yyyyMMdd}_S{3}_{4}",
                _effectiveLabel, _symbol.Name, setup.TradingDateNy, setup.Id, suffix);
            if (!setup.DrawnObjectNames.Contains(name))
                setup.DrawnObjectNames.Add(name);
            return name;
        }

        private DateTime GetInitialDrawEndTimeUtc(DateTime startUtc)
        {
            return startUtc.AddMinutes(_tfMinutes * 20);
        }

        // C8 has exactly one visual: the asymmetric break-level line.
        // Bullish C8 (Sell setup) is green; bearish C8 (Buy setup) is light red.
        private void DrawC8Visuals(M7Setup setup)
        {
            if (!CanDrawOnChart() || setup == null || !setup.C8Found || !setup.C8C1OpenTimeUtc.HasValue)
                return;
            try
            {
                string name = MakeObjectName(setup, "C8BreakLevelLine");
                Chart.RemoveObject(name);
                DateTime startUtc = setup.C8C1OpenTimeUtc.Value;
                DateTime endUtc = GetInitialDrawEndTimeUtc(startUtc);
                Color color = setup.Direction == TradeType.Sell
                    ? Color.LimeGreen
                    : Color.FromArgb(255, 180, 180);
                var line = Chart.DrawTrendLine(name, startUtc, setup.C8BreakLevel, endUtc, setup.C8BreakLevel, color, 2, LineStyle.Solid);
                if (line != null)
                    line.IsInteractive = false;
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("Chart draw warning (C8 break level): {0}", ex.Message);
            }
        }

        // M8 is drawn only as a light-purple golden-gap rectangle. Entry/SL/TP
        // lines and all legacy M7/M8 extreme lines are intentionally not drawn.
        private void DrawGoldenFvgVisuals(M7Setup setup)
        {
            if (!CanDrawOnChart() || setup == null || setup.LastGoldenFvg == null)
                return;
            try
            {
                GoldenFvgInfo g = setup.LastGoldenFvg;
                string name = MakeObjectName(setup, "M8GapBox");
                Chart.RemoveObject(name);
                DateTime endUtc = GetInitialDrawEndTimeUtc(g.C1OpenTimeUtc);
                Color purple = Color.FromArgb(80, 176, 111, 230);
                var rect = Chart.DrawRectangle(name, g.C1OpenTimeUtc, g.GapLow, endUtc, g.GapHigh, purple);
                if (rect != null)
                {
                    rect.IsFilled = true;
                    rect.IsInteractive = false;
                }
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("Chart draw warning (M8 golden gap): {0}", ex.Message);
            }
        }

        private void UpdateSetupStatusVisual(M7Setup setup)
        {
            // Status text is intentionally not drawn.
        }

        private void ExtendActiveSetupVisuals(DateTime currentBarOpenUtc)
        {
            if (!CanDrawOnChart())
                return;
            try
            {
                foreach (var setup in _setups.Where(s => s.TradingDateNy == _currentTradingDateNy).ToList())
                {
                    if (IsPreEntryTerminalState(setup.State) || setup.State == SetupState.SetupCompleted)
                        continue;
                    DateTime targetEnd = currentBarOpenUtc.AddMinutes(_tfMinutes * 4);
                    if (setup.C8Found)
                        ExtendChartObjectTime(setup, "C8BreakLevelLine", targetEnd);
                    if (setup.LastGoldenFvg != null)
                        ExtendChartObjectTime(setup, "M8GapBox", targetEnd);
                }
            }
            catch
            {
                // Ignore chart extension errors.
            }
        }

        private void ExtendChartObjectTime(M7Setup setup, string suffix, DateTime newTime2)
        {
            string name = string.Format(CultureInfo.InvariantCulture, "M7GF_{0}_{1}_{2:yyyyMMdd}_S{3}_{4}",
                _effectiveLabel, _symbol.Name, setup.TradingDateNy, setup.Id, suffix);
            var obj = Chart.FindObject(name);
            if (obj is ChartRectangle rect && newTime2 > rect.Time2)
                rect.Time2 = newTime2;
            else if (obj is ChartTrendLine line && newTime2 > line.Time2)
                line.Time2 = newTime2;
        }

        private void CleanupDayChartDrawings(DateTime nyDate)
        {
            if (Chart == null || RunningMode == RunningMode.Optimization || RunningMode == RunningMode.SilentBacktesting)
                return;
            try
            {
                string dayPrefix = string.Format(CultureInfo.InvariantCulture, "M7GF_{0}_{1}_{2:yyyyMMdd}_",
                    _effectiveLabel, _symbol.Name, nyDate);
                string botPrefix = string.Format(CultureInfo.InvariantCulture, "M7GF_{0}_{1}_",
                    _effectiveLabel, _symbol.Name);
                var toRemove = Chart.Objects
                    .Where(o => o != null && o.Name != null &&
                        (o.Name.StartsWith(dayPrefix, StringComparison.Ordinal) ||
                         o.Name.StartsWith(botPrefix, StringComparison.Ordinal)))
                    .Select(o => o.Name)
                    .ToList();
                foreach (string objName in toRemove)
                    Chart.RemoveObject(objName);
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("Chart cleanup warning: {0}", ex.Message);
            }
        }

        private void RedrawActiveVisualsOnStart()
        {
            if (!CanDrawOnChart())
                return;
            foreach (var setup in _setups.Where(s => s.TradingDateNy == _currentTradingDateNy).ToList())
            {
                if (IsPreEntryTerminalState(setup.State) || setup.State == SetupState.SetupCompleted)
                    continue;
                if (setup.C8Found)
                    DrawC8Visuals(setup);
                if (setup.LastGoldenFvg != null)
                    DrawGoldenFvgVisuals(setup);
                UpdateSetupStatusVisual(setup);
            }
            if (_bars != null && _bars.Count >= 4)
            {
                try { UpdateRangeZoneDrawings(_bars.Count - 2); } catch { }
            }
        }

        #endregion

        #region Range Zones (all qualified ranges)

        // Every qualified three-candle gap from Range Calculation Start through the
        // bot end time produces a range. RangeLow/RangeHigh are the Low/High of C2.
        private bool IsRangeZoneEnabled()
        {
            return EnableRangeZoneFilter;
        }

        private static TimeFrame MapRangeZoneTimeFrame(RangeZoneTimeframe tf, out int minutes)
        {
            switch (tf)
            {
                case RangeZoneTimeframe.M15:
                    minutes = 15;
                    return TimeFrame.Minute15;
                case RangeZoneTimeframe.M30:
                    minutes = 30;
                    return TimeFrame.Minute30;
                case RangeZoneTimeframe.H1:
                    minutes = 60;
                    return TimeFrame.Hour;
                case RangeZoneTimeframe.H4:
                    minutes = 240;
                    return TimeFrame.Hour4;
                case RangeZoneTimeframe.M5:
                default:
                    minutes = 5;
                    return TimeFrame.Minute5;
            }
        }

        private DateTime GetSessionStartUtc(DateTime tradingDateNy)
        {
            TimeSpan startTod = GetStartTimeOfDay();
            DateTime sessionStartNy = tradingDateNy.Date.Add(startTod);
            return ConvertNyToUtc(sessionStartNy);
        }

        private TimeSpan GetRangeStartTimeOfDay()
        {
            int h = Math.Max(0, Math.Min(23, RangeCalculationStartHourNy));
            int m = Math.Max(0, Math.Min(59, RangeCalculationStartMinuteNy));
            return new TimeSpan(h, m, 0);
        }

        private DateTime GetRangeCalculationStartUtc(DateTime tradingDateNy)
        {
            TimeSpan rangeTod = GetRangeStartTimeOfDay();
            DateTime candidateNy = tradingDateNy.Date.Add(rangeTod);
            if (EnableTradingEndTime)
            {
                TimeSpan botStartTod = GetStartTimeOfDay();
                TimeSpan botEndTod = GetEndTimeOfDay();
                if (botEndTod < botStartTod && rangeTod < botStartTod)
                    candidateNy = candidateNy.AddDays(1);
            }
            return ConvertNyToUtc(candidateNy);
        }

        // In last-before-start mode the range search must include the pre-start
        // portion of the NY calendar date, rather than the post-start session scan.
        private DateTime GetRangeZoneScanStartUtc(DateTime tradingDateNy)
        {
            if (RangeValidityMode == RangeZoneValidityMode.LastRangeBeforeBotStart)
                return ConvertNyToUtc(tradingDateNy.Date.Add(GetRangeStartTimeOfDay()));
            return GetRangeCalculationStartUtc(tradingDateNy);
        }

        private bool IsValidRangeZoneBarOhlc(Bars sourceBars, int idx)
        {
            if (sourceBars == null || idx < 0 || idx >= sourceBars.Count)
                return false;
            double open = sourceBars.OpenPrices[idx];
            double high = sourceBars.HighPrices[idx];
            double low = sourceBars.LowPrices[idx];
            double close = sourceBars.ClosePrices[idx];
            if (!IsFiniteDouble(open) || !IsFiniteDouble(high) || !IsFiniteDouble(low) || !IsFiniteDouble(close))
                return false;
            if (open <= 0 || high <= 0 || low <= 0 || close <= 0)
                return false;
            return high >= low && high >= open && high >= close && low <= open && low <= close;
        }

        private Bars GetRangeZoneBars()
        {
            return _rangeBars != null ? _rangeBars : _bars;
        }

        private int GetRangeZoneBarsMinutes()
        {
            Bars rangeBars = GetRangeZoneBars();
            if (rangeBars != null && object.ReferenceEquals(rangeBars, _bars))
                return _tfMinutes;
            return _rangeTfMinutes > 0 ? _rangeTfMinutes : _tfMinutes;
        }

        private int FindLastClosedRangeZoneBarIndex(DateTime asOfCloseUtc)
        {
            Bars rangeBars = GetRangeZoneBars();
            int rangeMinutes = GetRangeZoneBarsMinutes();
            if (rangeBars == null || rangeBars.Count == 0 || rangeMinutes <= 0)
                return -1;

            DateTime maxOpenUtc = NormalizeUtc(asOfCloseUtc).AddMinutes(-rangeMinutes);
            int low = 0;
            int high = rangeBars.Count - 1;
            int result = -1;
            while (low <= high)
            {
                int mid = low + (high - low) / 2;
                DateTime candidate = NormalizeUtc(rangeBars.OpenTimes[mid]);
                if (candidate <= maxOpenUtc)
                {
                    result = mid;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }
            return result;
        }

        private int FindFirstRangeZoneBarIndexAtOrAfter(DateTime utcTime)
        {
            Bars rangeBars = GetRangeZoneBars();
            if (rangeBars == null || rangeBars.Count == 0)
                return -1;

            DateTime target = NormalizeUtc(utcTime);
            int low = 0;
            int high = rangeBars.Count - 1;
            int result = -1;
            while (low <= high)
            {
                int mid = low + (high - low) / 2;
                DateTime candidate = NormalizeUtc(rangeBars.OpenTimes[mid]);
                if (candidate >= target)
                {
                    result = mid;
                    high = mid - 1;
                }
                else
                {
                    low = mid + 1;
                }
            }
            return result;
        }

        private RangeZoneInfo TryBuildRangeZoneGap(Bars sourceBars, int c3Idx, bool bullish, out bool progHigh, out bool progClose)
        {
            progHigh = false;
            progClose = false;
            if (sourceBars == null || c3Idx < 2 || !IsValidSymbolSpecs())
                return null;
            if (!IsValidRangeZoneBarOhlc(sourceBars, c3Idx - 2) ||
                !IsValidRangeZoneBarOhlc(sourceBars, c3Idx - 1) ||
                !IsValidRangeZoneBarOhlc(sourceBars, c3Idx))
                return null;

            int c1Idx = c3Idx - 2;
            int c2Idx = c3Idx - 1;
            double c1High = NormalizePrice(sourceBars.HighPrices[c1Idx]);
            double c1Low = NormalizePrice(sourceBars.LowPrices[c1Idx]);
            double c2High = NormalizePrice(sourceBars.HighPrices[c2Idx]);
            double c2Low = NormalizePrice(sourceBars.LowPrices[c2Idx]);
            double c3High = NormalizePrice(sourceBars.HighPrices[c3Idx]);
            double c3Low = NormalizePrice(sourceBars.LowPrices[c3Idx]);
            double minGap = _symbol.TickSize * 0.5;

            double gapLow;
            double gapHigh;
            if (bullish)
            {
                if ((c3Low - c1High) < minGap)
                    return null;
                gapLow = c1High;
                gapHigh = c3Low;
            }
            else
            {
                if ((c1Low - c3High) < minGap)
                    return null;
                gapLow = c3High;
                gapHigh = c1Low;
            }

            int prevIdx = c1Idx - 1;
            if (prevIdx >= 0 && IsValidRangeZoneBarOhlc(sourceBars, prevIdx))
            {
                double prevHigh = NormalizePrice(sourceBars.HighPrices[prevIdx]);
                double prevLow = NormalizePrice(sourceBars.LowPrices[prevIdx]);
                double cl1 = NormalizePrice(sourceBars.ClosePrices[c1Idx]);
                double cl2 = NormalizePrice(sourceBars.ClosePrices[c2Idx]);
                double cl3 = NormalizePrice(sourceBars.ClosePrices[c3Idx]);
                if (bullish)
                {
                    progHigh = c1High > prevHigh && c2High > c1High && c3High > c2High;
                    progClose = cl1 > prevHigh && cl2 > c1High && cl3 > c2High;
                }
                else
                {
                    progHigh = c1Low < prevLow && c2Low < c1Low && c3Low < c2Low;
                    progClose = cl1 < prevLow && cl2 < c1Low && cl3 < c2Low;
                }
            }

            return new RangeZoneInfo
            {
                Bullish = bullish,
                C1OpenTimeUtc = NormalizeUtc(sourceBars.OpenTimes[c1Idx]),
                C2OpenTimeUtc = NormalizeUtc(sourceBars.OpenTimes[c2Idx]),
                C3OpenTimeUtc = NormalizeUtc(sourceBars.OpenTimes[c3Idx]),
                GapLow = NormalizePrice(gapLow),
                GapHigh = NormalizePrice(gapHigh),
                RangeLow = NormalizePrice(c2Low),
                RangeHigh = NormalizePrice(c2High),
                ProgHigh = progHigh,
                ProgClose = progClose
            };
        }

        private bool IsRangeZoneSessionBar(int c1RangeIdx, DateTime tradingDateNy)
        {
            Bars rangeBars = GetRangeZoneBars();
            if (rangeBars == null || c1RangeIdx < 0 || c1RangeIdx >= rangeBars.Count)
                return false;

            if (RangeValidityMode == RangeZoneValidityMode.LastRangeBeforeBotStart)
            {
                // Use UTC boundaries here so an overnight NY session does not
                // reclassify a valid pre-start range as the previous session.
                DateTime c1Utc = NormalizeUtc(rangeBars.OpenTimes[c1RangeIdx]);
                DateTime rangeStartUtc = GetRangeZoneScanStartUtc(tradingDateNy);
                DateTime botStartUtc = GetSessionStartUtc(tradingDateNy);
                return c1Utc >= rangeStartUtc && c1Utc < botStartUtc;
            }

            DateTime c1Ny = ConvertUtcToNy(NormalizeUtc(rangeBars.OpenTimes[c1RangeIdx]));
            if (GetTradingSessionDateNy(c1Ny) != tradingDateNy.Date)
                return false;

            TimeSpan startTod = GetRangeStartTimeOfDay();
            if (!EnableTradingEndTime)
                return c1Ny.TimeOfDay >= startTod;

            TimeSpan endTod = GetEndTimeOfDay();
            if (endTod > startTod)
                return c1Ny.TimeOfDay >= startTod && c1Ny.TimeOfDay < endTod;
            if (endTod < startTod)
                return c1Ny.TimeOfDay >= startTod || c1Ny.TimeOfDay < endTod;
            return c1Ny.TimeOfDay >= startTod;
        }

        private bool IsRangeZoneMatchingCurrentSettings(RangeZoneInfo info)
        {
            if (info == null)
                return false;
            TimeSpan startTod = GetRangeStartTimeOfDay();
            return info.TimeframeMinutes == GetRangeZoneBarsMinutes() &&
                   info.StartHourNy == startTod.Hours &&
                   info.StartMinuteNy == startTod.Minutes &&
                   IsFiniteDouble(info.RangeHigh) && IsFiniteDouble(info.RangeLow) &&
                   IsFiniteDouble(info.GapHigh) && IsFiniteDouble(info.GapLow) &&
                   info.RangeLow > 0 && info.RangeHigh >= info.RangeLow &&
                   info.GapHigh >= info.GapLow &&
                   info.C1OpenTimeUtc < info.C2OpenTimeUtc && info.C2OpenTimeUtc < info.C3OpenTimeUtc;
        }

        // Applies the selected validity rule to both freshly detected and restored
        // ranges. In last-before-start mode only the newest completed pre-start
        // range survives; it remains valid for the rest of the bot session.
        private List<RangeZoneInfo> GetValidRangeZonesForCurrentMode(
            IEnumerable<RangeZoneInfo> source,
            DateTime tradingDateNy,
            DateTime asOfCloseUtc)
        {
            DateTime asOfUtc = NormalizeUtc(asOfCloseUtc);
            List<RangeZoneInfo> valid = source == null
                ? new List<RangeZoneInfo>()
                : source.Where(z => z != null && IsRangeZoneMatchingCurrentSettings(z) &&
                    z.C3OpenTimeUtc.AddMinutes(Math.Max(1, z.TimeframeMinutes)) <= asOfUtc).ToList();

            if (RangeValidityMode != RangeZoneValidityMode.LastRangeBeforeBotStart)
                return valid;

            DateTime dateKey = tradingDateNy.Date;
            DateTime rangeStartUtc = GetRangeZoneScanStartUtc(dateKey);
            DateTime botStartUtc = GetSessionStartUtc(dateKey);
            return valid.Where(z =>
                    z.C1OpenTimeUtc >= rangeStartUtc &&
                    z.C3OpenTimeUtc.AddMinutes(Math.Max(1, z.TimeframeMinutes)) <= botStartUtc)
                .OrderByDescending(z => z.C3OpenTimeUtc)
                .ThenByDescending(z => z.C1OpenTimeUtc)
                .Take(1)
                .ToList();
        }

        private void AddQualifiedRangeZone(
            List<RangeZoneInfo> zones,
            RangeZoneInfo gap,
            DateTime dateKey,
            DateTime rangeStartUtc)
        {
            if (gap == null)
                return;
            bool qualified = RangeZoneProgressionBasis == RangeProgressionBasis.HighStairStep
                ? gap.ProgHigh
                : gap.ProgClose;
            if (!qualified)
                return;

            gap.TradingDateNy = dateKey;
            gap.SessionStartUtc = rangeStartUtc;
            gap.TimeframeMinutes = GetRangeZoneBarsMinutes();
            TimeSpan startTod = GetRangeStartTimeOfDay();
            gap.StartHourNy = startTod.Hours;
            gap.StartMinuteNy = startTod.Minutes;
            zones.Add(gap);
        }

        // Scan every qualified triplet, not only the first one. Only range bars
        // closed by asOfCloseUtc are used, preventing look-ahead.
        private bool FindQualifiedRangeZoneGaps(
            DateTime tradingDateNy,
            DateTime asOfCloseUtc,
            out List<RangeZoneInfo> zones)
        {
            zones = new List<RangeZoneInfo>();
            Bars rangeBars = GetRangeZoneBars();
            if (rangeBars == null || rangeBars.Count < 3 || !IsValidSymbolSpecs())
                return false;

            DateTime dateKey = tradingDateNy.Date;
            int rangeUpToIdx = FindLastClosedRangeZoneBarIndex(asOfCloseUtc);
            if (rangeUpToIdx < 2)
                return false;

            DateTime rangeStartUtc = GetRangeZoneScanStartUtc(dateKey);
            int firstSessionIdx = FindFirstRangeZoneBarIndexAtOrAfter(rangeStartUtc);
            // C1 needs one previous range bar for the progression test.
            int lowerIdx = Math.Max(1, firstSessionIdx < 0 ? rangeUpToIdx : firstSessionIdx);
            for (int idx = lowerIdx + 2; idx <= rangeUpToIdx; idx++)
            {
                int c1Idx = idx - 2;
                if (c1Idx < lowerIdx || !IsRangeZoneSessionBar(c1Idx, dateKey))
                    continue;

                bool ph;
                bool pc;
                RangeZoneInfo bullish = TryBuildRangeZoneGap(rangeBars, idx, true, out ph, out pc);
                AddQualifiedRangeZone(zones, bullish, dateKey, rangeStartUtc);
                RangeZoneInfo bearish = TryBuildRangeZoneGap(rangeBars, idx, false, out ph, out pc);
                AddQualifiedRangeZone(zones, bearish, dateKey, rangeStartUtc);
            }
            return zones.Count > 0;
        }

        private bool TryGetRangeZones(
            DateTime tradingDateNy,
            DateTime asOfCloseUtc,
            out List<RangeZoneInfo> zones,
            out string failureReason)
        {
            zones = null;
            failureReason = string.Empty;
            if (!IsRangeZoneEnabled())
            {
                failureReason = "RangeZoneDisabled";
                return false;
            }

            Bars rangeBars = GetRangeZoneBars();
            if (tradingDateNy == DateTime.MinValue || rangeBars == null || rangeBars.Count < 3 || !IsValidSymbolSpecs())
            {
                failureReason = "BarsOrSymbolUnavailable";
                return false;
            }

            DateTime dateKey = tradingDateNy.Date;
            List<RangeZoneInfo> found;
            if (FindQualifiedRangeZoneGaps(dateKey, asOfCloseUtc, out found) && found.Count > 0)
            {
                _rangeZonesByDate[dateKey] = found;
                List<RangeZoneInfo> validFound = GetValidRangeZonesForCurrentMode(found, dateKey, asOfCloseUtc);
                if (validFound.Count > 0)
                {
                    zones = validFound;
                    _loggedMissingRangeZoneDates.Remove(dateKey);
                    if (EnableDetailedLogs && _loggedRangeZoneDates.Add(dateKey))
                        Print("Range Zones computed | NY Date={0:yyyy-MM-dd} | Detected={1} | Valid={2} | Mode={3} | RangeTF={4}", dateKey, found.Count, validFound.Count, RangeValidityMode, RangeTimeframe);
                    return true;
                }
            }

            // A restored range can be used if historical bars are temporarily unavailable,
            // but never expose a range whose C3 had not closed by asOfCloseUtc.
            List<RangeZoneInfo> cached;
            if (_rangeZonesByDate.TryGetValue(dateKey, out cached) && cached != null)
            {
                zones = GetValidRangeZonesForCurrentMode(cached, dateKey, asOfCloseUtc);
                if (zones.Count > 0)
                    return true;
            }

            failureReason = "NoQualifiedGapYet";
            if (EnableDetailedLogs && _loggedMissingRangeZoneDates.Add(dateKey))
                Print("Range Zones not formed yet | NY Date={0:yyyy-MM-dd} | RangeTF={1}", dateKey, RangeTimeframe);
            return false;
        }

        private void PreloadHistoryForRangeZone(DateTime sessionDateNy, DateTime nowUtc)
        {
            if (!IsRangeZoneEnabled() || RunningMode != RunningMode.RealTime || _rangeBars == null ||
                object.ReferenceEquals(_rangeBars, _bars))
                return;
            try
            {
                int attempts = 0;
                while (_rangeBars.Count < 100 && attempts < 20)
                {
                    if (_rangeBars.LoadMoreHistory() <= 0)
                        break;
                    attempts++;
                }
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("Range Zone history preload warning (continuing): {0}", ex.Message);
            }
        }

        private void TryEnsureCurrentSessionRangeZone(DateTime barOpenUtc, DateTime barCloseUtc)
        {
            if (!IsRangeZoneEnabled() || _currentTradingDateNy == DateTime.MinValue)
                return;
            if (barCloseUtc <= GetRangeZoneScanStartUtc(_currentTradingDateNy))
                return;

            List<RangeZoneInfo> zones;
            string reason;
            if (TryGetRangeZones(_currentTradingDateNy, barCloseUtc, out zones, out reason))
            {
                foreach (RangeZoneInfo zone in zones)
                    DrawRangeZoneBox(zone, barOpenUtc);
            }
        }

        private void PruneOldRangeZones()
        {
            var keepDates = new HashSet<DateTime>();
            if (_currentTradingDateNy != DateTime.MinValue)
                keepDates.Add(_currentTradingDateNy.Date);
            foreach (var s in _setups)
                keepDates.Add(s.TradingDateNy.Date);
            foreach (var key in _rangeZonesByDate.Keys.ToList())
            {
                if (!keepDates.Contains(key))
                    _rangeZonesByDate.Remove(key);
            }
            _loggedRangeZoneDates.RemoveWhere(d => !keepDates.Contains(d));
            _loggedMissingRangeZoneDates.RemoveWhere(d => !keepDates.Contains(d));
        }

        private bool IsCandleOverlappingRangeZone(int barIdx, RangeZoneInfo zone)
        {
            if (zone == null || !IsValidBarOhlc(barIdx))
                return false;
            double eps = GetPriceEpsilon();
            double candleHigh = NormalizePrice(_bars.HighPrices[barIdx]);
            double candleLow = NormalizePrice(_bars.LowPrices[barIdx]);
            return candleLow <= zone.RangeHigh + eps && candleHigh >= zone.RangeLow - eps;
        }

        private bool IsCandleOutsideRangeZone(int barIdx, RangeZoneInfo zone)
        {
            if (zone == null || !IsValidBarOhlc(barIdx))
                return false;
            double eps = GetPriceEpsilon();
            double candleHigh = NormalizePrice(_bars.HighPrices[barIdx]);
            double candleLow = NormalizePrice(_bars.LowPrices[barIdx]);
            return candleHigh < zone.RangeLow - eps || candleLow > zone.RangeHigh + eps;
        }

        // C8 must have one candle completely outside a range and a different candle
        // touching/overlapping that same range. Touching counts as inside/overlap.
        private bool IsC8RangeInOutValid(int c1Idx, int c2Idx, int c3Idx, RangeZoneInfo zone)
        {
            int[] indices = { c1Idx, c2Idx, c3Idx };
            int outsideIdx = -1;
            int insideIdx = -1;
            for (int p = 0; p < indices.Length; p++)
            {
                int idx = indices[p];
                if (IsCandleOverlappingRangeZone(idx, zone))
                {
                    if (insideIdx < 0)
                        insideIdx = idx;
                }
                else if (IsCandleOutsideRangeZone(idx, zone))
                {
                    if (outsideIdx < 0)
                        outsideIdx = idx;
                }
            }
            return outsideIdx >= 0 && insideIdx >= 0 && outsideIdx != insideIdx;
        }

        // Resolve the range selected at C8 time as of the candidate M8 close.
        private bool TryGetRangeZoneForSetup(M7Setup setup, int m8C3Idx, out RangeZoneInfo zone, out string failureReason)
        {
            zone = null;
            failureReason = string.Empty;
            if (setup == null || !IsValidBarOhlc(m8C3Idx))
            {
                failureReason = "InvalidM8C3";
                return false;
            }

            DateTime m8C3CloseUtc = NormalizeUtc(_bars.OpenTimes[m8C3Idx]).AddMinutes(_tfMinutes);
            List<RangeZoneInfo> zones;
            if (!TryGetRangeZones(setup.TradingDateNy, m8C3CloseUtc, out zones, out failureReason))
                return false;

            bool requiredBullish = setup.Direction == TradeType.Buy;
            if (setup.SelectedRangeC1OpenTimeUtc.HasValue)
            {
                zone = zones.FirstOrDefault(z =>
                    z.C1OpenTimeUtc == setup.SelectedRangeC1OpenTimeUtc.Value &&
                    z.Bullish == requiredBullish);
                if (zone == null)
                {
                    failureReason = "SelectedRangeNotValid";
                    return false;
                }
                return true;
            }

            // Backward-compatible fallback for an older saved setup without a range key.
            if (!setup.C8C1OpenTimeUtc.HasValue || !setup.C8C3OpenTimeUtc.HasValue)
            {
                failureReason = "MissingC8RangeIdentity";
                return false;
            }
            int c8C1Idx = FindBarIndexByOpenTime(setup.C8C1OpenTimeUtc.Value);
            int c8C3Idx = FindBarIndexByOpenTime(setup.C8C3OpenTimeUtc.Value);
            if (c8C1Idx < 0 || c8C3Idx < 0 || c8C3Idx - c8C1Idx != 2)
            {
                failureReason = "MissingC8Bars";
                return false;
            }
            zone = zones.Where(z => z.Bullish == requiredBullish &&
                    IsC8RangeInOutValid(c8C1Idx, c8C1Idx + 1, c8C3Idx, z))
                .OrderBy(z => z.C1OpenTimeUtc)
                .FirstOrDefault();
            if (zone == null)
            {
                failureReason = "NoCompatibleRange";
                return false;
            }
            setup.SelectedRangeC1OpenTimeUtc = zone.C1OpenTimeUtc;
            setup.SelectedRangeBullish = zone.Bullish;
            return true;
        }

        private string MakeRangeZoneObjectName(RangeZoneInfo zone, string suffix)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "M7GF_{0}_{1}_{2:yyyyMMdd}_RangeZone_{3:yyyyMMddHHmmss}_{4}",
                _effectiveLabel, _symbol.Name, zone.TradingDateNy, zone.C1OpenTimeUtc, suffix);
        }

        private void DrawRangeZoneBox(RangeZoneInfo zone, DateTime currentBarOpenUtc)
        {
            if (!CanDrawOnChart() || zone == null)
                return;
            try
            {
                DateTime endTime = zone.C2OpenTimeUtc.AddMinutes(GetRangeZoneBarsMinutes() * Math.Max(1, RangeZoneExtendBars));
                DateTime extendTo = NormalizeUtc(currentBarOpenUtc).AddMinutes(_tfMinutes * 4);
                if (extendTo > endTime)
                    endTime = extendTo;

                string boxName = MakeRangeZoneObjectName(zone, "Box");
                var existing = Chart.FindObject(boxName) as ChartRectangle;
                if (existing != null)
                {
                    if (endTime > existing.Time2)
                        existing.Time2 = endTime;
                    return;
                }

                Color fillColor = Color.FromArgb(55, 255, 215, 0);
                var rect = Chart.DrawRectangle(boxName, zone.C2OpenTimeUtc, zone.RangeLow, endTime, zone.RangeHigh, fillColor);
                if (rect != null)
                {
                    rect.IsFilled = true;
                    rect.IsInteractive = false;
                }

                string hiName = MakeRangeZoneObjectName(zone, "HiLine");
                var hiLine = Chart.DrawTrendLine(hiName, zone.C2OpenTimeUtc, zone.RangeHigh, endTime, zone.RangeHigh, Color.Gold, 1, LineStyle.Solid);
                if (hiLine != null)
                    hiLine.IsInteractive = false;
                string loName = MakeRangeZoneObjectName(zone, "LoLine");
                var loLine = Chart.DrawTrendLine(loName, zone.C2OpenTimeUtc, zone.RangeLow, endTime, zone.RangeLow, Color.Gold, 1, LineStyle.Solid);
                if (loLine != null)
                    loLine.IsInteractive = false;
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("Chart draw warning (Range Zone box): {0}", ex.Message);
            }
        }

        // Remove only this bot's old chart objects on startup. They are redrawn below
        // using the new C8 break-level and M8 gap visuals.
        private void RemoveLegacyRangePatternDrawings()
        {
            if (!CanDrawOnChart())
                return;
            try
            {
                string botPrefix = string.Format(CultureInfo.InvariantCulture, "M7GF_{0}_{1}_", _effectiveLabel, _symbol.Name);
                var toRemove = Chart.Objects
                    .Where(o => o != null && o.Name != null && o.Name.StartsWith(botPrefix, StringComparison.Ordinal))
                    .Select(o => o.Name)
                    .ToList();
                foreach (string objName in toRemove)
                    Chart.RemoveObject(objName);
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("Legacy chart cleanup warning: {0}", ex.Message);
            }
        }

        private void UpdateRangeZoneDrawings(int currentClosedIdx)
        {
            if (!IsRangeZoneEnabled() || !CanDrawOnChart() || _bars == null)
                return;
            if (currentClosedIdx < 2 || currentClosedIdx >= _bars.Count || _currentTradingDateNy == DateTime.MinValue)
                return;
            try
            {
                DateTime barOpenUtc = NormalizeUtc(_bars.OpenTimes[currentClosedIdx]);
                DateTime barCloseUtc = barOpenUtc.AddMinutes(_tfMinutes);
                List<RangeZoneInfo> zones;
                string reason;
                if (TryGetRangeZones(_currentTradingDateNy, barCloseUtc, out zones, out reason))
                {
                    foreach (RangeZoneInfo zone in zones)
                        DrawRangeZoneBox(zone, barOpenUtc);
                }
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("Chart draw warning (Range Zones): {0}", ex.Message);
            }
        }

        #endregion

        #region CSV Reporting (Section 21)

        private string ResolveCsvPath()
        {
            // Restricted-access cBots must use paths inside their own data folder.
            // Treat a custom path as a file name, not an absolute/external path.
            if (!string.IsNullOrWhiteSpace(CsvFilePath))
            {
                string name = System.IO.Path.GetFileName(CsvFilePath.Trim().Replace('\\', '/'));
                if (!string.IsNullOrWhiteSpace(name) && name != "." && name != "..")
                    return SanitizeFileComponent(name);
            }

            string safeSym = SanitizeFileComponent(_symbol.Name);
            string safeLbl = SanitizeFileComponent(_effectiveLabel);
            return string.Format(CultureInfo.InvariantCulture, "M7GoldenFVG_{0}_{1}.csv", safeSym, safeLbl);
        }

        private void RecordSetupCsvIfFinal(M7Setup setup)
        {
            if (!EnableCsvExport || _csvDisabledDueToError || setup.CsvRecorded || setup.CsvQueued || RunningMode == RunningMode.Optimization)
                return;

            string m7Dir = setup.Direction == TradeType.Buy ? "Bullish" : "Bearish";
            DateTime c8TimeUtc = setup.C8C1OpenTimeUtc.HasValue
                ? setup.C8C1OpenTimeUtc.Value
                : (setup.C8C3OpenTimeUtc.HasValue ? setup.C8C3OpenTimeUtc.Value : DateTime.MinValue);
            string m7Time = c8TimeUtc == DateTime.MinValue
                ? ""
                : ConvertUtcToNy(c8TimeUtc).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            // The legacy sweep column remains for CSV compatibility, but no sweep
            // condition or sweep timestamp is used by this version.
            string sweepTime = "";

            string m8Time = setup.LastGoldenFvg != null
                ? ConvertUtcToNy(setup.LastGoldenFvg.C3OpenTimeUtc).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : "";

            string entry = setup.LastGoldenFvg != null ? FormatPrice(setup.LastGoldenFvg.EntryPrice) : "";
            string sl = setup.LastGoldenFvg != null ? FormatPrice(setup.LastGoldenFvg.StopLossPrice) : "";
            string tp = setup.LastGoldenFvg != null ? FormatPrice(setup.LastGoldenFvg.TakeProfitPrice) : "";
            string rr = setup.LastGoldenFvg != null ? string.Format(CultureInfo.InvariantCulture, "1:{0:0.##}", setup.LastGoldenFvg.RiskRewardRatio) : "";
            string vol = setup.VolumeUnits > 0 ? setup.VolumeUnits.ToString("0.##", CultureInfo.InvariantCulture) : "";

            string line = string.Join(",",
                CsvEscape(setup.TradingDateNy.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                CsvEscape(_symbol.Name),
                CsvEscape(TradingTimeframe.ToString()),
                CsvEscape(m7Dir),
                CsvEscape(m7Time),
                CsvEscape(sweepTime),
                CsvEscape(m8Time),
                CsvEscape(entry),
                CsvEscape(sl),
                CsvEscape(tp),
                CsvEscape(rr),
                CsvEscape(vol),
                CsvEscape(setup.OrderStatus),
                CsvEscape(setup.TradeResult),
                CsvEscape(setup.InvalidationReason));

            lock (CsvFileSync)
            {
                if (setup.CsvRecorded || setup.CsvQueued || _csvDisabledDueToError)
                    return;

                _pendingCsvRows.Add(new PendingCsvRow { Line = line, Setup = setup });
                setup.CsvQueued = true;

                if (RunningMode == RunningMode.RealTime || _pendingCsvRows.Count >= 20)
                    FlushPendingCsvRows();
            }
        }

        private static bool IsFinalStateForCsv(SetupState state)
        {
            return IsPreEntryTerminalState(state) || state == SetupState.SetupCompleted;
        }

        private void RetryCsvPersistence(DateTime currentUtc)
        {
            if (!EnableCsvExport || _csvDisabledDueToError || RunningMode == RunningMode.Optimization)
                return;

            if ((currentUtc - _lastCsvRetryUtc).TotalSeconds < 5.0)
                return;

            _lastCsvRetryUtc = currentUtc;
            FlushPendingCsvRows();

            foreach (M7Setup setup in _setups.ToList())
            {
                if (!setup.CsvRecorded && IsFinalStateForCsv(setup.State))
                    RecordSetupCsvIfFinal(setup);
            }

            FlushPendingCsvRows();
        }

        private void FlushPendingCsvRows()
        {
            lock (CsvFileSync)
            {
                if (!EnableCsvExport || _csvDisabledDueToError || _pendingCsvRows.Count == 0 || RunningMode == RunningMode.Optimization)
                    return;

                try
                {
                    string dir = System.IO.Path.GetDirectoryName(_resolvedCsvPath);
                    if (!string.IsNullOrWhiteSpace(dir) && !System.IO.Directory.Exists(dir))
                        System.IO.Directory.CreateDirectory(dir);

                    bool exists = System.IO.File.Exists(_resolvedCsvPath);
                    bool needsHeader = !exists;
                    if (exists)
                    {
                        var fi = new System.IO.FileInfo(_resolvedCsvPath);
                        needsHeader = !fi.Exists || fi.Length == 0;
                    }

                    if (needsHeader)
                    {
                        const string header = "Date,Symbol,Timeframe,Direction,C8 Formation Time,Unused Legacy Sweep Time,Golden FVG Time,Entry,Stop Loss,Take Profit,Risk Reward,Volume,Order Status,Trade Result,Invalidation Reason";
                        System.IO.File.AppendAllText(_resolvedCsvPath, header + Environment.NewLine, Encoding.UTF8);
                    }

                    System.IO.File.AppendAllLines(_resolvedCsvPath, _pendingCsvRows.Select(row => row.Line), Encoding.UTF8);

                    // The append call returned successfully: only now is persistence confirmed.
                    foreach (PendingCsvRow row in _pendingCsvRows)
                    {
                        if (row.Setup != null)
                        {
                            row.Setup.CsvRecorded = true;
                            row.Setup.CsvQueued = false;
                        }
                    }
                    _pendingCsvRows.Clear();
                }
                catch (Exception ex)
                {
                    if (ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                    {
                        _csvDisabledDueToError = true;
                        foreach (PendingCsvRow row in _pendingCsvRows)
                        {
                            if (row.Setup != null)
                                row.Setup.CsvQueued = false;
                        }
                        _pendingCsvRows.Clear();
                        if (EnableDetailedLogs)
                            Print("CSV export disabled due to filesystem permission restriction ({0}): {1}", _resolvedCsvPath, ex.Message);
                    }
                    else
                    {
                        // Prevent unbounded memory growth if CSV file remains locked externally
                        if (_pendingCsvRows.Count > 500)
                        {
                            List<PendingCsvRow> droppedRows = _pendingCsvRows.GetRange(0, _pendingCsvRows.Count - 500);
                            foreach (PendingCsvRow row in droppedRows)
                            {
                                if (row.Setup != null)
                                    row.Setup.CsvQueued = false;
                            }
                            _pendingCsvRows.RemoveRange(0, _pendingCsvRows.Count - 500);
                        }

                        if (EnableDetailedLogs)
                            Print("CSV export warning ({0}): {1}", _resolvedCsvPath, ex.Message);
                    }
                }
            }
        }

        private static string CsvEscape(string val)
        {
            if (string.IsNullOrEmpty(val))
                return "\"\"";
            string cleaned = val.Replace("\r", " ").Replace("\n", " ");
            return "\"" + cleaned.Replace("\"", "\"\"") + "\"";
        }

        #endregion

        #region Restart State Persistence & Reconciliation (Section 19)

        private void SaveStateToLocalStorage(bool flushNow = false)
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append("META|")
                  .Append(_currentTradingDateNy.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
                  .Append(_nextSetupId.ToString(CultureInfo.InvariantCulture)).Append('|')
                  .Append(_dailyTradesCount.ToString(CultureInfo.InvariantCulture)).Append('|')
                  .Append(_lastProcessedBarOpenTimeUtc.ToString("o", CultureInfo.InvariantCulture)).Append('|')
                  .Append(_endOfDayCleaned ? "1" : "0").Append('|')
                  .Append(_tradingHaltedForDay ? "1" : "0").Append('|')
                  .Append(_closeAllCompletedNyDate.Ticks == 0
                      ? ""
                      : _closeAllCompletedNyDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).AppendLine();


                List<RangeZoneInfo> todayRangeZones;
                if (EnableRangeZoneFilter &&
                    _rangeZonesByDate.TryGetValue(_currentTradingDateNy.Date, out todayRangeZones) &&
                    todayRangeZones != null)
                {
                    foreach (RangeZoneInfo todayRangeZone in todayRangeZones.Where(IsRangeZoneMatchingCurrentSettings))
                    {
                        sb.Append("RANGEZONE|")
                          .Append(todayRangeZone.TradingDateNy.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
                          .Append(todayRangeZone.Bullish ? "1" : "0").Append('|')
                          .Append(todayRangeZone.TimeframeMinutes.ToString(CultureInfo.InvariantCulture)).Append('|')
                          .Append(todayRangeZone.StartHourNy.ToString(CultureInfo.InvariantCulture)).Append('|')
                          .Append(todayRangeZone.StartMinuteNy.ToString(CultureInfo.InvariantCulture)).Append('|')
                          .Append(todayRangeZone.RangeHigh.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                          .Append(todayRangeZone.RangeLow.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                          .Append(todayRangeZone.GapHigh.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                          .Append(todayRangeZone.GapLow.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                          .Append(todayRangeZone.C1OpenTimeUtc.ToString("o", CultureInfo.InvariantCulture)).Append('|')
                          .Append(todayRangeZone.C2OpenTimeUtc.ToString("o", CultureInfo.InvariantCulture)).Append('|')
                          .Append(todayRangeZone.C3OpenTimeUtc.ToString("o", CultureInfo.InvariantCulture)).Append('|')
                          .Append(todayRangeZone.SessionStartUtc.ToString("o", CultureInfo.InvariantCulture)).AppendLine();
                    }
                }

                foreach (var s in _setups.ToList())
                {
                    bool hasOpenPos = s.State == SetupState.PositionOpened;
                    bool hasLiveOrUnresolvedOrder = s.PendingOrderId > 0 || IsPendingState(s.State);
                    bool hasUnfinishedState = !IsPreEntryTerminalState(s.State) && s.State != SetupState.SetupCompleted;
                    if (s.TradingDateNy != _currentTradingDateNy && !hasOpenPos && !hasLiveOrUnresolvedOrder && !hasUnfinishedState)
                        continue;

                    sb.Append("SETUP|")
                      .Append(s.Id.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.TradingDateNy.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
                      .Append((int)s.Direction).Append('|')
                      .Append((int)s.State).Append('|')
                      .Append(s.M7FormationTimeUtc.ToString("o", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.M7C1OpenTimeUtc.ToString("o", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.M7C2OpenTimeUtc.ToString("o", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.M7C3OpenTimeUtc.ToString("o", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.M7GapLow.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.M7GapHigh.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.M7C3High.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.M7C3Low.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.LiquidityLevel.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.LiquiditySwept ? "1" : "0").Append('|')
                      .Append(s.SweepTimeUtc.HasValue ? s.SweepTimeUtc.Value.ToString("o", CultureInfo.InvariantCulture) : "").Append('|')
                      .Append(s.SweepBarOpenTimeUtc.HasValue ? s.SweepBarOpenTimeUtc.Value.ToString("o", CultureInfo.InvariantCulture) : "").Append('|')
                      .Append(s.SweepExtremePrice.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.VolumeUnits.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.PendingOrderId.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.PositionId.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(SanitizeField(s.OrderComment)).Append('|')
                      .Append(SanitizeField(s.OrderStatus)).Append('|')
                      .Append(SanitizeField(s.TradeResult)).Append('|')
                      .Append(SanitizeField(s.InvalidationReason)).Append('|')
                      .Append(s.CsvRecorded ? "1" : "0").Append('|')
                      .Append(s.GoldenFvgs.Count.ToString(CultureInfo.InvariantCulture));

                    if (s.LastGoldenFvg != null)
                    {
                        var g = s.LastGoldenFvg;
                        sb.Append('|').Append(g.SequenceNumber.ToString(CultureInfo.InvariantCulture))
                          .Append('|').Append(g.C1OpenTimeUtc.ToString("o", CultureInfo.InvariantCulture))
                          .Append('|').Append(g.C2OpenTimeUtc.ToString("o", CultureInfo.InvariantCulture))
                          .Append('|').Append(g.C3OpenTimeUtc.ToString("o", CultureInfo.InvariantCulture))
                          .Append('|').Append(g.ConfirmCandleOpenTimeUtc.ToString("o", CultureInfo.InvariantCulture))
                          .Append('|').Append(g.ConfirmCandlePositionInFvg.ToString(CultureInfo.InvariantCulture))
                          .Append('|').Append(g.GapLow.ToString("R", CultureInfo.InvariantCulture))
                          .Append('|').Append(g.GapHigh.ToString("R", CultureInfo.InvariantCulture))
                          .Append('|').Append(g.EntryPrice.ToString("R", CultureInfo.InvariantCulture))
                          .Append('|').Append(g.StopLossPrice.ToString("R", CultureInfo.InvariantCulture))
                          .Append('|').Append(g.TakeProfitPrice.ToString("R", CultureInfo.InvariantCulture))
                          .Append('|').Append(g.OneRPrice.ToString("R", CultureInfo.InvariantCulture))
                          .Append('|').Append(g.RiskRewardRatio.ToString("R", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        // 13 empty Golden FVG slots (fields 27..39) keep the C8 fields at fixed indices 40..47
                        for (int k = 0; k < 13; k++)
                            sb.Append("|");
                    }

                    // C8 fields at 40..45; legacy fields at 46..47 are serialization-only.
                    // Selected range identity is appended at 48..49.
                    sb.Append('|').Append(s.C8Found ? "1" : "0")
                      .Append('|').Append(s.C8C1OpenTimeUtc.HasValue ? s.C8C1OpenTimeUtc.Value.ToString("o", CultureInfo.InvariantCulture) : "")
                      .Append('|').Append(s.C8C3OpenTimeUtc.HasValue ? s.C8C3OpenTimeUtc.Value.ToString("o", CultureInfo.InvariantCulture) : "")
                      .Append('|').Append(s.C8GapLow.ToString("R", CultureInfo.InvariantCulture))
                      .Append('|').Append(s.C8GapHigh.ToString("R", CultureInfo.InvariantCulture))
                      .Append('|').Append(s.C8BreakLevel.ToString("R", CultureInfo.InvariantCulture))
                      .Append('|').Append(s.M7C1High.ToString("R", CultureInfo.InvariantCulture))
                      .Append('|').Append(s.M7C1Low.ToString("R", CultureInfo.InvariantCulture))
                      .Append('|').Append(s.SelectedRangeC1OpenTimeUtc.HasValue ? s.SelectedRangeC1OpenTimeUtc.Value.ToString("o", CultureInfo.InvariantCulture) : "")
                      .Append('|').Append(s.SelectedRangeC1OpenTimeUtc.HasValue ? (s.SelectedRangeBullish ? "1" : "0") : "");

                    sb.AppendLine();
                }

                string payload = sb.ToString();
                if (!string.Equals(payload, _lastSavedStatePayload, StringComparison.Ordinal))
                {
                    LocalStorage.SetString(_storageKey, payload, LocalStorageScope.Type);
                    _lastSavedStatePayload = payload;
                }

                if (flushNow)
                    LocalStorage.Flush(LocalStorageScope.Type);
            }
            catch (Exception ex)
            {
                // Force a full SetString retry on the next save; a failed Flush must not make
                // the in-memory payload look durably persisted.
                _lastSavedStatePayload = null;
                if (EnableDetailedLogs)
                    Print("State save warning: {0}", ex.Message);
            }
        }

        private bool ValidateRestoredSetup(M7Setup setup)
        {
            if (setup == null || setup.Id <= 0)
                return false;

            if (setup.C8Found)
            {
                // New C8-seeded records do not depend on legacy M7 fields.
                if (!setup.C8C1OpenTimeUtc.HasValue || !setup.C8C3OpenTimeUtc.HasValue ||
                    setup.C8C1OpenTimeUtc.Value >= setup.C8C3OpenTimeUtc.Value ||
                    !IsFiniteDouble(setup.C8GapLow) || !IsFiniteDouble(setup.C8GapHigh) ||
                    !IsFiniteDouble(setup.C8BreakLevel) ||
                    setup.C8GapLow <= 0 || setup.C8GapHigh <= 0 || setup.C8BreakLevel <= 0 ||
                    setup.C8GapHigh < setup.C8GapLow)
                    return false;

                if (setup.SelectedRangeC1OpenTimeUtc.HasValue &&
                    (setup.SelectedRangeC1OpenTimeUtc.Value == DateTime.MinValue ||
                     setup.SelectedRangeBullish != (setup.Direction == TradeType.Buy)))
                    return false;
            }
            else
            {
                // Read old pre-C8 records without applying any liquidity rule. They
                // are never used to seed a new setup by the revised strategy.
                if (setup.M7C1OpenTimeUtc == DateTime.MinValue ||
                    setup.M7C2OpenTimeUtc == DateTime.MinValue ||
                    setup.M7C3OpenTimeUtc == DateTime.MinValue ||
                    setup.M7C1OpenTimeUtc >= setup.M7C2OpenTimeUtc ||
                    setup.M7C2OpenTimeUtc >= setup.M7C3OpenTimeUtc)
                    return false;
                if (!IsFiniteDouble(setup.M7GapLow) || !IsFiniteDouble(setup.M7GapHigh) ||
                    !IsFiniteDouble(setup.M7C3High) || !IsFiniteDouble(setup.M7C3Low) ||
                    setup.M7GapLow <= 0 || setup.M7GapHigh <= 0 ||
                    setup.M7C3High <= 0 || setup.M7C3Low <= 0 ||
                    setup.M7GapHigh < setup.M7GapLow || setup.M7C3High < setup.M7C3Low)
                    return false;
            }

            if (IsPendingState(setup.State))
            {
                if (!setup.C8Found || setup.PendingOrderId <= 0 || setup.LastGoldenFvg == null)
                    return false;
            }
            if (setup.State == SetupState.PositionOpened && setup.PositionId <= 0)
                return false;

            GoldenFvgInfo g = setup.LastGoldenFvg;
            if (g != null)
            {
                if (g.SequenceNumber <= 0 ||
                    g.C1OpenTimeUtc == DateTime.MinValue || g.C2OpenTimeUtc == DateTime.MinValue || g.C3OpenTimeUtc == DateTime.MinValue ||
                    g.C1OpenTimeUtc >= g.C2OpenTimeUtc || g.C2OpenTimeUtc >= g.C3OpenTimeUtc ||
                    g.ConfirmCandleOpenTimeUtc < g.C1OpenTimeUtc || g.ConfirmCandleOpenTimeUtc > g.C3OpenTimeUtc ||
                    g.ConfirmCandlePositionInFvg < 1 || g.ConfirmCandlePositionInFvg > 3 ||
                    !IsFiniteDouble(g.GapLow) || !IsFiniteDouble(g.GapHigh) ||
                    !IsFiniteDouble(g.EntryPrice) || !IsFiniteDouble(g.StopLossPrice) ||
                    !IsFiniteDouble(g.TakeProfitPrice) || !IsFiniteDouble(g.OneRPrice) ||
                    !IsFiniteDouble(g.RiskRewardRatio) ||
                    g.GapLow <= 0 || g.GapHigh <= 0 || g.EntryPrice <= 0 ||
                    g.StopLossPrice <= 0 || g.TakeProfitPrice <= 0 || g.OneRPrice <= 0 ||
                    g.RiskRewardRatio <= 0 || g.GapHigh < g.GapLow)
                    return false;

                if (setup.Direction == TradeType.Buy)
                {
                    if (!(g.StopLossPrice < g.EntryPrice && g.TakeProfitPrice > g.EntryPrice && g.OneRPrice > g.EntryPrice))
                        return false;
                }
                else
                {
                    if (!(g.StopLossPrice > g.EntryPrice && g.TakeProfitPrice < g.EntryPrice && g.OneRPrice < g.EntryPrice))
                        return false;
                }

                double oneRDistance = Math.Abs(g.OneRPrice - g.EntryPrice);
                double tpDistance = Math.Abs(g.TakeProfitPrice - g.EntryPrice);
                // OneRPrice stores configurable R, not a fixed configured-R/TP ratio.
                if (oneRDistance <= 0 || tpDistance <= 0)
                    return false;
            }
            return true;
        }

        private bool RestoreStateFromLocalStorage(DateTime expectedNyDate)
        {
            try
            {
                string raw = LocalStorage.GetString(_storageKey, LocalStorageScope.Type);
                if (string.IsNullOrWhiteSpace(raw) &&
                    !string.IsNullOrWhiteSpace(_legacyStorageKey) &&
                    !string.Equals(_legacyStorageKey, _storageKey, StringComparison.Ordinal))
                {
                    raw = LocalStorage.GetString(_legacyStorageKey, LocalStorageScope.Type);
                }

                if (string.IsNullOrWhiteSpace(raw))
                    return false;

                string[] lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                    return false;

                DateTime savedDate = DateTime.MinValue;
                int savedNextId = 1;
                int savedDailyTrades = 0;
                DateTime savedLastBar = DateTime.MinValue;
                bool savedCleaned = false;
                bool savedHalted = false;
                DateTime savedCloseAllDate = DateTime.MinValue;
                var restoredRangeZones = new List<RangeZoneInfo>();
                var restoredSetups = new List<M7Setup>();

                foreach (string line in lines)
                {
                    string[] p = line.Split('|');
                    if (p.Length >= 7 && p[0] == "META")
                    {
                        DateTime.TryParseExact(p[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out savedDate);
                        int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out savedNextId);
                        int.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out savedDailyTrades);
                        DateTime.TryParse(p[4], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out savedLastBar);
                        savedCleaned = p[5] == "1";
                        savedHalted = p[6] == "1";
                        if (p.Length >= 8 && !string.IsNullOrEmpty(p[7]))
                            DateTime.TryParseExact(p[7], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out savedCloseAllDate);
                    }
                    else if (p.Length >= 14 && p[0] == "RANGEZONE")
                    {
                        try
                        {
                            DateTime rzDate = DateTime.ParseExact(p[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None);
                            bool rzBullish = p[2] == "1";
                            int rzTfMin = int.Parse(p[3], CultureInfo.InvariantCulture);
                            int rzStartHour = int.Parse(p[4], CultureInfo.InvariantCulture);
                            int rzStartMin = int.Parse(p[5], CultureInfo.InvariantCulture);
                            double rzHigh = double.Parse(p[6], CultureInfo.InvariantCulture);
                            double rzLow = double.Parse(p[7], CultureInfo.InvariantCulture);
                            double rzGapHigh = double.Parse(p[8], CultureInfo.InvariantCulture);
                            double rzGapLow = double.Parse(p[9], CultureInfo.InvariantCulture);
                            DateTime rzC1Utc = NormalizeUtc(DateTime.Parse(p[10], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
                            DateTime rzC2Utc = NormalizeUtc(DateTime.Parse(p[11], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
                            DateTime rzC3Utc = NormalizeUtc(DateTime.Parse(p[12], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
                            DateTime rzSessionStartUtc = NormalizeUtc(DateTime.Parse(p[13], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));

                            var candidateRange = new RangeZoneInfo
                            {
                                TradingDateNy = rzDate.Date,
                                Bullish = rzBullish,
                                C1OpenTimeUtc = rzC1Utc,
                                C2OpenTimeUtc = rzC2Utc,
                                C3OpenTimeUtc = rzC3Utc,
                                GapLow = rzGapLow,
                                GapHigh = rzGapHigh,
                                RangeHigh = rzHigh,
                                RangeLow = rzLow,
                                TimeframeMinutes = rzTfMin,
                                StartHourNy = rzStartHour,
                                StartMinuteNy = rzStartMin,
                                SessionStartUtc = rzSessionStartUtc
                            };

                            if (candidateRange.TradingDateNy == expectedNyDate.Date &&
                                rzC1Utc < rzC2Utc && rzC2Utc < rzC3Utc &&
                                rzSessionStartUtc <= rzC1Utc &&
                                IsRangeZoneMatchingCurrentSettings(candidateRange))
                            {
                                restoredRangeZones.Add(candidateRange);
                            }
                        }
                        catch (Exception rzEx)
                        {
                            if (EnableDetailedLogs)
                                Print("State restore skipped malformed RANGEZONE line: {0}", rzEx.Message);
                        }
                    }
                    else if (p.Length >= 27 && p[0] == "SETUP")
                    {
                        // Parse each setup record defensively so one malformed line cannot discard all valid setups
                        try
                        {
                            int dirInt = int.Parse(p[3], CultureInfo.InvariantCulture);
                            int stateInt = int.Parse(p[4], CultureInfo.InvariantCulture);
                            if (!Enum.IsDefined(typeof(TradeType), dirInt) || !Enum.IsDefined(typeof(SetupState), stateInt))
                                continue;

                            double m7GapLow = double.Parse(p[9], CultureInfo.InvariantCulture);
                            double m7GapHigh = double.Parse(p[10], CultureInfo.InvariantCulture);
                            double m7C3High = double.Parse(p[11], CultureInfo.InvariantCulture);
                            double m7C3Low = double.Parse(p[12], CultureInfo.InvariantCulture);
                            double liqLevel = double.Parse(p[13], CultureInfo.InvariantCulture);
                            double sweepExt = double.Parse(p[17], CultureInfo.InvariantCulture);
                            double volUnits = double.Parse(p[18], CultureInfo.InvariantCulture);

                            if (!IsFiniteDouble(m7GapLow) || !IsFiniteDouble(m7GapHigh) ||
                                !IsFiniteDouble(m7C3High) || !IsFiniteDouble(m7C3Low) ||
                                !IsFiniteDouble(liqLevel) || !IsFiniteDouble(sweepExt) || !IsFiniteDouble(volUnits))
                                continue;

                            var s = new M7Setup
                            {
                                Id = int.Parse(p[1], CultureInfo.InvariantCulture),
                                TradingDateNy = DateTime.ParseExact(p[2], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None),
                                Direction = (TradeType)dirInt,
                                State = (SetupState)stateInt,
                                M7FormationTimeUtc = NormalizeUtc(DateTime.Parse(p[5], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                                M7C1OpenTimeUtc = NormalizeUtc(DateTime.Parse(p[6], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                                M7C2OpenTimeUtc = NormalizeUtc(DateTime.Parse(p[7], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                                M7C3OpenTimeUtc = NormalizeUtc(DateTime.Parse(p[8], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                                M7GapLow = m7GapLow,
                                M7GapHigh = m7GapHigh,
                                M7C3High = m7C3High,
                                M7C3Low = m7C3Low,
                                LiquidityLevel = liqLevel,
                                LiquiditySwept = p[14] == "1",
                                SweepTimeUtc = string.IsNullOrEmpty(p[15]) ? (DateTime?)null : NormalizeUtc(DateTime.Parse(p[15], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                                SweepBarOpenTimeUtc = string.IsNullOrEmpty(p[16]) ? (DateTime?)null : NormalizeUtc(DateTime.Parse(p[16], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                                SweepExtremePrice = sweepExt,
                                VolumeUnits = volUnits,
                                PendingOrderId = long.Parse(p[19], CultureInfo.InvariantCulture),
                                PositionId = long.Parse(p[20], CultureInfo.InvariantCulture),
                                OrderComment = p[21],
                                OrderStatus = p[22],
                                TradeResult = p[23],
                                InvalidationReason = p[24],
                                CsvRecorded = p[25] == "1"
                            };

                            int gfvgCount = Math.Min(1000, Math.Max(0, int.Parse(p[26], CultureInfo.InvariantCulture)));

                            if (p.Length >= 40 && p[27].Length > 0)
                            {
                                double gGapLow = double.Parse(p[33], CultureInfo.InvariantCulture);
                                double gGapHigh = double.Parse(p[34], CultureInfo.InvariantCulture);
                                double gEntry = double.Parse(p[35], CultureInfo.InvariantCulture);
                                double gSl = double.Parse(p[36], CultureInfo.InvariantCulture);
                                double gTp = double.Parse(p[37], CultureInfo.InvariantCulture);
                                double gOneR = double.Parse(p[38], CultureInfo.InvariantCulture);
                                double gRr = double.Parse(p[39], CultureInfo.InvariantCulture);

                                if (!IsFiniteDouble(gGapLow) || !IsFiniteDouble(gGapHigh) || !IsFiniteDouble(gEntry) ||
                                    !IsFiniteDouble(gSl) || !IsFiniteDouble(gTp) || !IsFiniteDouble(gOneR) || !IsFiniteDouble(gRr))
                                    continue;

                                var g = new GoldenFvgInfo
                                {
                                    SequenceNumber = int.Parse(p[27], CultureInfo.InvariantCulture),
                                    C1OpenTimeUtc = NormalizeUtc(DateTime.Parse(p[28], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                                    C2OpenTimeUtc = NormalizeUtc(DateTime.Parse(p[29], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                                    C3OpenTimeUtc = NormalizeUtc(DateTime.Parse(p[30], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                                    ConfirmCandleOpenTimeUtc = NormalizeUtc(DateTime.Parse(p[31], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                                    ConfirmCandlePositionInFvg = int.Parse(p[32], CultureInfo.InvariantCulture),
                                    GapLow = gGapLow,
                                    GapHigh = gGapHigh,
                                    EntryPrice = gEntry,
                                    StopLossPrice = gSl,
                                    TakeProfitPrice = gTp,
                                    OneRPrice = gOneR,
                                    RiskRewardRatio = gRr
                                };
                                s.LastGoldenFvg = g;
                                for (int i = 0; i < Math.Max(1, gfvgCount); i++)
                                    s.GoldenFvgs.Add(g);
                            }

                            // C8 fields occupy fixed indices 40..47. Older records without
                            // them remain C8Found=false and are not used to seed new setups.
                            if (p.Length >= 48)
                            {
                                s.C8Found = p[40] == "1";
                                s.C8C1OpenTimeUtc = string.IsNullOrEmpty(p[41]) ? (DateTime?)null : NormalizeUtc(DateTime.Parse(p[41], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
                                s.C8C3OpenTimeUtc = string.IsNullOrEmpty(p[42]) ? (DateTime?)null : NormalizeUtc(DateTime.Parse(p[42], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
                                double c8GapLow = double.Parse(p[43], CultureInfo.InvariantCulture);
                                double c8GapHigh = double.Parse(p[44], CultureInfo.InvariantCulture);
                                double c8Break = double.Parse(p[45], CultureInfo.InvariantCulture);
                                double m7c1High = double.Parse(p[46], CultureInfo.InvariantCulture);
                                double m7c1Low = double.Parse(p[47], CultureInfo.InvariantCulture);

                                if (!IsFiniteDouble(c8GapLow) || !IsFiniteDouble(c8GapHigh) || !IsFiniteDouble(c8Break) ||
                                    !IsFiniteDouble(m7c1High) || !IsFiniteDouble(m7c1Low))
                                    continue;

                                s.C8GapLow = c8GapLow;
                                s.C8GapHigh = c8GapHigh;
                                s.C8BreakLevel = c8Break;
                                s.M7C1High = m7c1High;
                                s.M7C1Low = m7c1Low;
                            }

                            if (p.Length >= 50 && !string.IsNullOrEmpty(p[48]))
                            {
                                s.SelectedRangeC1OpenTimeUtc = NormalizeUtc(DateTime.Parse(p[48], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
                                s.SelectedRangeBullish = p[49] == "1";
                            }

                            if (!ValidateRestoredSetup(s))
                            {
                                if (EnableDetailedLogs)
                                    Print("State restore skipped inconsistent SETUP {0}: invalid state/price geometry.", s.Id);
                                continue;
                            }

                            restoredSetups.Add(s);
                        }
                        catch (Exception lineEx)
                        {
                            if (EnableDetailedLogs)
                                Print("State restore skipped malformed SETUP line: {0}", lineEx.Message);
                        }
                    }
                }

                if (savedDate == DateTime.MinValue)
                    return false;

                _setups.Clear();
                _detectedC8Keys.Clear();
                _rangeZonesByDate.Clear();
                _loggedRangeZoneDates.Clear();
                _loggedMissingRangeZoneDates.Clear();
                _setups.AddRange(restoredSetups);
                _nextSetupId = Math.Max(1, Math.Max(savedNextId, _setups.Count == 0 ? 1 : _setups.Max(x => x.Id) + 1));

                if (savedDate == expectedNyDate && restoredRangeZones.Count > 0 && IsRangeZoneEnabled())
                {
                    var rangesByDate = restoredRangeZones
                        .GroupBy(r => r.TradingDateNy.Date)
                        .ToDictionary(g => g.Key, g => g.ToList());
                    foreach (var pair in rangesByDate)
                    {
                        _rangeZonesByDate[pair.Key] = pair.Value;
                        _loggedRangeZoneDates.Add(pair.Key);
                    }
                }

                foreach (var s in _setups.Where(x => x.TradingDateNy == expectedNyDate))
                {
                    DateTime c8KeyTime = s.C8C1OpenTimeUtc.HasValue ? s.C8C1OpenTimeUtc.Value : s.M7C1OpenTimeUtc;
                    string key = string.Format(CultureInfo.InvariantCulture, "{0}|{1:o}", s.Direction, c8KeyTime);
                    _detectedC8Keys.Add(key);
                }

                if (savedDate == expectedNyDate)
                {
                    _currentTradingDateNy = savedDate;
                    _dailyTradesCount = Math.Max(0, savedDailyTrades);
                    DateTime latestClosedBarUtc = _bars.Count >= 2
                        ? NormalizeUtc(_bars.OpenTimes[_bars.Count - 2])
                        : DateTime.MinValue;
                    _lastProcessedBarOpenTimeUtc = savedLastBar > DateTime.MinValue
                        ? NormalizeUtc(savedLastBar)
                        : latestClosedBarUtc;
                    if (latestClosedBarUtc > DateTime.MinValue && _lastProcessedBarOpenTimeUtc > latestClosedBarUtc)
                        _lastProcessedBarOpenTimeUtc = latestClosedBarUtc;
                    _endOfDayCleaned = savedCleaned;
                    _tradingHaltedForDay = savedHalted;
                }
                else
                {
                    // New NY session since last shutdown: retain unresolved orders/open positions for reconciliation, reset today's counters
                    _currentTradingDateNy = expectedNyDate;
                    _dailyTradesCount = 0;
                    _lastProcessedBarOpenTimeUtc = _bars.Count >= 2 ? NormalizeUtc(_bars.OpenTimes[_bars.Count - 2]) : DateTime.MinValue;
                    _endOfDayCleaned = false;
                    _tradingHaltedForDay = false;
                }

                _closeAllCompletedNyDate = savedCloseAllDate;
                if (savedCloseAllDate.Ticks == 0 || savedCloseAllDate.Date != expectedNyDate)
                    _closeAllCompletedNyDate = DateTime.MinValue;
                else if (!savedCleaned)
                    _closeAllCompletedNyDate = DateTime.MinValue;
                _closeAllCleanSinceUtc = DateTime.MinValue;
                if (EnableCloseAllAtNewYorkTime && IsCloseAllBlockingTrading(ConvertUtcToNy(NormalizeUtc(Server.TimeInUtc))))
                    _tradingHaltedForDay = true;

                return true;
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("State restore warning (starting fresh): {0}", ex.Message);
                _setups.Clear();
                _detectedC8Keys.Clear();
                _rangeZonesByDate.Clear();
                _loggedRangeZoneDates.Clear();
                _loggedMissingRangeZoneDates.Clear();
                return false;
            }
        }

        private void ReconcileBrokerStateOnStart(DateTime todayNyDate)
        {
            _dailyTradesCount = CountBrokerTradesForNyDate(todayNyDate);

            foreach (var setup in _setups.ToList())
            {
                if (IsPendingState(setup.State))
                {
                    var order = PendingOrders.FirstOrDefault(o =>
                        o != null &&
                        string.Equals(o.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                        o.Label == _effectiveLabel &&
                        (o.Id == setup.PendingOrderId ||
                         (!string.IsNullOrEmpty(setup.OrderComment) && o.Comment == setup.OrderComment)));

                    // A pending order from a previous NY session must never survive a restart
                    // without monitoring. Cancel it first; retain tracking only if the broker
                    // refuses cancellation so configured-R/EOD retries can continue safely.
                    if (setup.TradingDateNy < todayNyDate)
                    {
                        bool cancelConfirmed = false;
                        if (order != null)
                        {
                            try
                            {
                                MarkSelfCancelAttempt(order.Id);
                                TradeResult cancelResult = CancelPendingOrder(order);
                                bool gone = PendingOrders.FirstOrDefault(o => o != null && o.Id == order.Id) == null;
                                cancelConfirmed = (cancelResult != null && cancelResult.IsSuccessful) ||
                                                  (cancelResult != null && cancelResult.Error == ErrorCode.EntityNotFound && gone);
                                if (!cancelConfirmed && EnableDetailedLogs)
                                    Print("WARNING: Failed to confirm cancellation of previous-session pending order {0} during startup reconciliation; tracking retained.", order.Id);
                            }
                            catch (Exception ex)
                            {
                                if (EnableDetailedLogs)
                                    Print("WARNING: Exception cancelling previous-session pending order {0}: {1}. Tracking retained.", order.Id, ex.Message);
                            }
                        }

                        if (TryReconcileMissingPendingOrder(setup))
                            continue;

                        bool stillLive = order != null && PendingOrders.Any(o => o != null && o.Id == order.Id);
                        if (order == null || cancelConfirmed)
                        {
                            setup.PendingOrderId = 0;
                            setup.ConsecutiveCancelFailures = 0;
                            setup.State = SetupState.SetupExpired;
                            setup.OrderStatus = "ExpiredPreviousSession";
                            setup.InvalidationReason = "PreviousSessionPendingOrderReconciledOnStart";
                            RecordSetupCsvIfFinal(setup);
                        }
                        else if (!stillLive && EnableDetailedLogs)
                        {
                            Print("WARNING: Previous-session pending order {0} disappeared without confirmed cancellation or fill history; retaining tracking for safer reconciliation.", order.Id);
                        }
                        continue;
                    }

                    if (order != null)
                    {
                        setup.PendingOrderId = order.Id;

                        if (!ValidateSubmittedPendingOrder(order, setup, setup.LastGoldenFvg, setup.VolumeUnits, out string validationReason))
                        {
                            MarkSelfCancelAttempt(order.Id);
                            TradeResult cancelResult = CancelPendingOrder(order);
                            bool gone = PendingOrders.FirstOrDefault(o => o != null && o.Id == order.Id) == null;
                            bool cancelConfirmed = (cancelResult != null && cancelResult.IsSuccessful) ||
                                                   (cancelResult != null && cancelResult.Error == ErrorCode.EntityNotFound && gone);

                            if (cancelConfirmed)
                            {
                                setup.PendingOrderId = 0;
                                setup.State = SetupState.SetupExpired;
                                setup.OrderStatus = "RejectedInvalidRecoveredOrder";
                                setup.InvalidationReason = validationReason;
                                RecordSetupCsvIfFinal(setup);
                            }
                            else
                            {
                                if (TryReconcileMissingPendingOrder(setup))
                                    continue;

                                setup.OrderStatus = "RecoveredOrderValidationFailed_CancelPending";
                                setup.InvalidationReason = validationReason;
                                if (EnableDetailedLogs)
                                    Print("CRITICAL: Recovered pending order {0} failed validation ({1}) and cancellation was not confirmed; tracking retained.", order.Id, validationReason);
                            }
                        }
                        continue;
                    }

                    if (TryReconcileMissingPendingOrder(setup))
                        continue;

                    setup.PendingOrderId = 0;
                    setup.ConsecutiveCancelFailures = 0;
                    setup.State = SetupState.SetupExpired;
                    setup.OrderStatus = "ExpiredOffline";
                    setup.InvalidationReason = "PendingOrderMissingAfterRestart";
                    RecordSetupCsvIfFinal(setup);
                }
                else if (setup.State == SetupState.PositionOpened)
                {
                    Position openPos = FindPositionForSetup(setup);
                    if (openPos != null)
                    {
                        EnsurePositionProtection(setup, openPos);
                        continue;
                    }

                    HistoricalTrade[] closedTrades = FindClosedTradesForSetup(setup);
                    if (closedTrades.Length > 0 && CompleteSetupFromClosedTrades(setup, closedTrades, "Closed_Recovered"))
                    {
                        // Fully closed history reconciled.
                    }
                    else
                    {
                        // Missing from one broker snapshot is not proof that a position closed.
                        // Keep the ID under periodic protection/reconciliation checks.
                        _positionsRequiringProtection.Add(setup.PositionId);
                        if (EnableDetailedLogs)
                            Print("WARNING: Recovered PositionOpened setup {0} has no matching open position or closed history yet; retaining it for later reconciliation.", setup.Id);
                    }
                }
            }

            PruneCompletedHistoricalSetups();
        }

        private void AuditOrphanBrokerOrdersOnStart()
        {
            try
            {
                var brokerBotOrders = PendingOrders
                    .Where(o => o != null &&
                                string.Equals(o.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                                o.Label == _effectiveLabel)
                    .ToList();

                foreach (var order in brokerBotOrders)
                {
                    bool isTracked = _setups.Any(s =>
                        s.PendingOrderId == order.Id ||
                        (!string.IsNullOrEmpty(s.OrderComment) && s.OrderComment == order.Comment));

                    if (isTracked)
                        continue;

                    if (EnableDetailedLogs)
                    {
                        Print("WARNING: Untracked/orphaned broker pending order detected on startup | OrderId={0} | {1} @ {2} | Comment={3}. Cancelling it because configured-R state is unavailable.",
                            order.Id, order.TradeType, FormatPrice(order.TargetPrice), order.Comment ?? string.Empty);
                    }

                    try
                    {
                        MarkSelfCancelAttempt(order.Id);
                        TradeResult cancelResult = CancelPendingOrder(order);
                        bool stillLive = PendingOrders.Any(o => o != null && o.Id == order.Id);

                        if (stillLive && (cancelResult == null || !cancelResult.IsSuccessful))
                        {
                            _orphanPendingOrderIds.Add(order.Id);
                            if (EnableDetailedLogs)
                                Print("CRITICAL: Failed to cancel orphaned pending order {0}; cancellation will be retried while the cBot runs.", order.Id);
                        }
                        else
                        {
                            _orphanPendingOrderIds.Remove(order.Id);
                        }
                    }
                    catch (Exception ex)
                    {
                        _orphanPendingOrderIds.Add(order.Id);
                        if (EnableDetailedLogs)
                            Print("CRITICAL: Exception cancelling orphaned pending order {0}: {1}. Cancellation will be retried.", order.Id, ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("AuditOrphanBrokerOrdersOnStart warning: {0}", ex.Message);
            }
        }

        private void RetryOrphanPendingOrderCancellation(DateTime currentUtc)
        {
            if (_orphanPendingOrderIds.Count == 0)
                return;

            if (RunningMode == RunningMode.RealTime &&
                (currentUtc - _lastOrphanCancelRetryUtc).TotalSeconds < 5.0)
                return;

            _lastOrphanCancelRetryUtc = currentUtc;

            foreach (long orderId in _orphanPendingOrderIds.ToList())
            {
                PendingOrder order = PendingOrders.FirstOrDefault(o =>
                    o != null && o.Id == orderId &&
                    string.Equals(o.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                    o.Label == _effectiveLabel);

                if (order == null)
                {
                    _orphanPendingOrderIds.Remove(orderId);
                    continue;
                }

                try
                {
                    MarkSelfCancelAttempt(orderId);
                    TradeResult result = CancelPendingOrder(order);
                    if ((result != null && result.IsSuccessful) ||
                        PendingOrders.FirstOrDefault(o => o != null && o.Id == orderId) == null)
                    {
                        _orphanPendingOrderIds.Remove(orderId);
                    }
                }
                catch (Exception ex)
                {
                    if (EnableDetailedLogs)
                        Print("Orphan pending-order cancellation retry failed for OrderId={0}: {1}", orderId, ex.Message);
                }
            }
        }

        private void AuditOrphanBrokerPositionsOnStart()
        {
            try
            {
                foreach (Position position in Positions)
                {
                    if (position == null ||
                        !string.Equals(position.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) ||
                        position.Label != _effectiveLabel)
                        continue;

                    bool isTracked = _setups.Any(s =>
                        s.State == SetupState.PositionOpened &&
                        (s.PositionId == position.Id ||
                         (!string.IsNullOrEmpty(s.OrderComment) && s.OrderComment == position.Comment)));

                    if (!isTracked)
                    {
                        if (EnableDetailedLogs)
                            Print("WARNING: Untracked bot position detected on startup | PositionId={0}. Verifying protection.", position.Id);
                        EnsurePositionProtection(null, position);
                    }
                }
            }
            catch (Exception ex)
            {
                if (EnableDetailedLogs)
                    Print("AuditOrphanBrokerPositionsOnStart warning: {0}", ex.Message);
            }
        }

        private void ReconcileHistoricalOpenSetups()
        {
            foreach (var setup in _setups.Where(s => s.State == SetupState.PositionOpened).ToList())
            {
                var openPos = FindPositionForSetup(setup);
                if (openPos != null)
                    continue;

                HistoricalTrade[] closedTrades = FindClosedTradesForSetup(setup);

                if (closedTrades.Length > 0 && CompleteSetupFromClosedTrades(setup, closedTrades, "Closed_Reconciled"))
                {
                    // Fully closed history reconciled.
                }
                else
                {
                    // Do not convert an unresolved position into a completed trade merely
                    // because the NY date rolled over. Keep monitoring until broker evidence
                    // proves it closed.
                    _positionsRequiringProtection.Add(setup.PositionId);
                    if (EnableDetailedLogs)
                        Print("WARNING: PositionOpened setup {0} still has no open-position or closed-history evidence at rollover; tracking retained.", setup.Id);
                }
            }
        }

        private void PruneCompletedHistoricalSetups()
        {
            _setups.RemoveAll(s =>
                s.TradingDateNy != _currentTradingDateNy &&
                s.State != SetupState.PositionOpened &&
                !IsPendingState(s.State) &&
                (IsPreEntryTerminalState(s.State) || s.State == SetupState.SetupCompleted));
        }

        #endregion

        #region Helper Utilities

        private DateTime GetTradingSessionDateNy(DateTime nyTime)
        {
            DateTime sessionDate = nyTime.Date;

            // For an explicitly configured overnight session, the after-midnight portion
            // still belongs to the session that opened on the previous NY calendar date.
            if (EnableTradingEndTime)
            {
                TimeSpan startTod = GetStartTimeOfDay();
                TimeSpan endTod = GetEndTimeOfDay();
                if (endTod < startTod && nyTime.TimeOfDay < startTod)
                    sessionDate = sessionDate.AddDays(-1);
            }

            return sessionDate;
        }

        private TimeSpan GetStartTimeOfDay()
        {
            int h = Math.Max(0, Math.Min(23, NewYorkStartHour));
            int m = Math.Max(0, Math.Min(59, NewYorkStartMinute));
            return new TimeSpan(h, m, 0);
        }

        private TimeSpan GetEndTimeOfDay()
        {
            int h = Math.Max(0, Math.Min(23, NewYorkEndHour));
            int m = Math.Max(0, Math.Min(59, NewYorkEndMinute));
            return new TimeSpan(h, m, 0);
        }

        private int GetEffectiveMaxDailyTrades()
        {
            return Math.Max(1, MaximumDailyTrades);
        }

        private bool HasDailyTradeCapacity()
        {
            if (_dailyTradesCount >= GetEffectiveMaxDailyTrades())
                return false;

            int liveBotPendingOrders = PendingOrders.Count(o =>
                o != null &&
                string.Equals(o.SymbolName, _symbol.Name, StringComparison.OrdinalIgnoreCase) &&
                o.Label == _effectiveLabel);
            int trackedPendingOrders = _setups.Count(s => IsPendingState(s.State) && s.PendingOrderId > 0);

            // Use the larger count so a temporarily incomplete broker snapshot cannot free
            // capacity that is still reserved by unresolved local tracking.
            return _dailyTradesCount + Math.Max(liveBotPendingOrders, trackedPendingOrders) < GetEffectiveMaxDailyTrades();
        }

        private double GetPriceEpsilon()
        {
            return (_symbol != null && IsFiniteDouble(_symbol.TickSize) && _symbol.TickSize > 0)
                ? _symbol.TickSize * 0.25
                : 1e-9;
        }

        private bool IsValidSymbolSpecs()
        {
            return _symbol != null &&
                   IsFiniteDouble(_symbol.TickSize) && _symbol.TickSize > 0 &&
                   IsFiniteDouble(_symbol.PipSize) && _symbol.PipSize > 0;
        }

        private bool IsValidBarOhlc(int idx)
        {
            if (_bars == null || idx < 0 || idx >= _bars.Count)
                return false;

            double open = _bars.OpenPrices[idx];
            double high = _bars.HighPrices[idx];
            double low = _bars.LowPrices[idx];
            double close = _bars.ClosePrices[idx];

            if (!IsFiniteDouble(open) || !IsFiniteDouble(high) || !IsFiniteDouble(low) || !IsFiniteDouble(close))
                return false;

            if (open <= 0 || high <= 0 || low <= 0 || close <= 0)
                return false;

            return high >= low && high >= open && high >= close && low <= open && low <= close;
        }

        private static bool IsFiniteDouble(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static double ComputeWeightedClosedPips(HistoricalTrade[] trades)
        {
            if (trades == null || trades.Length == 0)
                return 0.0;

            double totalVol = trades.Sum(t => t.VolumeInUnits);
            if (totalVol > 0)
                return trades.Sum(t => t.Pips * t.VolumeInUnits) / totalVol;

            return trades.Average(t => t.Pips);
        }

        private bool IsValidMarketQuote()
        {
            return _symbol != null &&
                   IsFiniteDouble(_symbol.Bid) && _symbol.Bid > 0 &&
                   IsFiniteDouble(_symbol.Ask) && _symbol.Ask > 0 &&
                   _symbol.Ask >= _symbol.Bid;
        }

        private string GetAccountAssetName()
        {
            return (Account != null && Account.Asset != null && !string.IsNullOrEmpty(Account.Asset.Name))
                ? Account.Asset.Name
                : "USD";
        }

        private static bool IsPreEntryTerminalState(SetupState state)
        {
            return state == SetupState.M7Invalidated ||
                   state == SetupState.PendingOrderCancelledAt1R ||
                   state == SetupState.SetupExpired;
        }

        private double GetCancelLimitAtR()
        {
            return !IsFiniteDouble(CancelLimitAtR) || CancelLimitAtR < 0.1
                ? 1.0
                : Math.Min(10.0, CancelLimitAtR);
        }

        private double GetRiskRewardRatio()
        {
            switch (RiskRewardPreset)
            {
                case RiskRewardOption.RR_1_1: return 1.0;
                case RiskRewardOption.RR_1_1_5: return 1.5;
                case RiskRewardOption.RR_1_2: return 2.0;
                case RiskRewardOption.RR_1_2_5: return 2.5;
                case RiskRewardOption.RR_1_3: return 3.0;
                case RiskRewardOption.RR_1_4: return 4.0;
                case RiskRewardOption.Custom:
                    return (!IsFiniteDouble(CustomRiskReward) || CustomRiskReward < 0.1) ? 1.0 : CustomRiskReward;
                default: return 1.0;
            }
        }

        private static TimeFrame MapTimeFrame(AllowedTimeframe tf, out int minutes)
        {
            switch (tf)
            {
                case AllowedTimeframe.M1:
                    minutes = 1;
                    return TimeFrame.Minute;
                case AllowedTimeframe.M3:
                    minutes = 3;
                    return TimeFrame.Minute3;
                case AllowedTimeframe.M5:
                    minutes = 5;
                    return TimeFrame.Minute5;
                case AllowedTimeframe.M15:
                    minutes = 15;
                    return TimeFrame.Minute15;
                case AllowedTimeframe.M30:
                    minutes = 30;
                    return TimeFrame.Minute30;
                case AllowedTimeframe.H1:
                    minutes = 60;
                    return TimeFrame.Hour;
                default:
                    minutes = 5;
                    return TimeFrame.Minute5;
            }
        }

        private static TimeZoneInfo ResolveNewYorkTimeZone()
        {
            string[] candidates = { "Eastern Standard Time", "America/New_York" };
            foreach (string id in candidates)
            {
                try
                {
                    return TimeZoneInfo.FindSystemTimeZoneById(id);
                }
                catch
                {
                    // Try next OS timezone identifier
                }
            }

            // Build DST-accurate US Eastern fallback (2nd Sunday in March 02:00 to 1st Sunday in November 02:00)
            try
            {
                TimeZoneInfo.TransitionTime dstStart = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
                    new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday);
                TimeZoneInfo.TransitionTime dstEnd = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
                    new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday);
                TimeZoneInfo.AdjustmentRule dstRule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                    DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1), dstStart, dstEnd);
                return TimeZoneInfo.CreateCustomTimeZone(
                    "NY_Fallback", TimeSpan.FromHours(-5), "Eastern Time", "EST", "EDT", new[] { dstRule });
            }
            catch
            {
                return TimeZoneInfo.CreateCustomTimeZone("NY_Fallback", TimeSpan.FromHours(-5), "NY", "NY");
            }
        }

        private DateTime ConvertUtcToNy(DateTime utcTime)
        {
            DateTime utc = NormalizeUtc(utcTime);
            return TimeZoneInfo.ConvertTimeFromUtc(utc, _nyTimeZone);
        }

        private DateTime ConvertNyToUtc(DateTime nyLocalTime)
        {
            DateTime unspecified = DateTime.SpecifyKind(nyLocalTime, DateTimeKind.Unspecified);
            if (_nyTimeZone.IsInvalidTime(unspecified))
            {
                int guard = 0;
                while (_nyTimeZone.IsInvalidTime(unspecified) && guard < 120)
                {
                    unspecified = unspecified.AddMinutes(1);
                    guard++;
                }
            }

            DateTime utc = TimeZoneInfo.ConvertTimeToUtc(unspecified, _nyTimeZone);
            return DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        }

        private static DateTime NormalizeUtc(DateTime dt)
        {
            return dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        }

        private int GetSafeSymbolDigits()
        {
            return _symbol == null ? 5 : Math.Max(0, Math.Min(15, _symbol.Digits));
        }

        private double NormalizePrice(double price)
        {
            if (!IsFiniteDouble(price))
                return 0.0;

            try
            {
                int digits = GetSafeSymbolDigits();
                if (_symbol != null && IsFiniteDouble(_symbol.TickSize) && _symbol.TickSize > 0)
                {
                    double stepped = Math.Round(price / _symbol.TickSize, MidpointRounding.AwayFromZero) * _symbol.TickSize;
                    double normalized = Math.Round(stepped, digits, MidpointRounding.AwayFromZero);
                    return IsFiniteDouble(normalized) ? normalized : 0.0;
                }

                double rounded = Math.Round(price, digits, MidpointRounding.AwayFromZero);
                return IsFiniteDouble(rounded) ? rounded : 0.0;
            }
            catch
            {
                return 0.0;
            }
        }

        private string FormatPrice(double price)
        {
            if (!IsFiniteDouble(price))
                return "0";
            return price.ToString("F" + GetSafeSymbolDigits(), CultureInfo.InvariantCulture);
        }

        private static string BuildStorageKey(string symbolName, string label)
        {
            // LocalStorage keys allow max 50 chars, ASCII alphanumeric and middle spaces only.
            // A stable hash prevents long symbol/label combinations from colliding after truncation.
            string readable = KeepAlphanumeric(symbolName);
            if (readable.Length > 12)
                readable = readable.Substring(0, 12);

            string hash;
            using (SHA256 sha = SHA256.Create())
            {
                byte[] data = Encoding.UTF8.GetBytes((symbolName ?? string.Empty) + "\u001f" + (label ?? string.Empty));
                byte[] digest = sha.ComputeHash(data);
                hash = BitConverter.ToString(digest).Replace("-", string.Empty).Substring(0, 16);
            }

            return ("M7GF " + readable + " " + hash).Trim();
        }

        private static string BuildLegacyStorageKey(string symbolName, string label)
        {
            string raw = "M7GF " + KeepAlphanumeric(symbolName) + " " + KeepAlphanumeric(label);
            raw = raw.Trim();
            if (raw.Length > 50)
                raw = raw.Substring(0, 50).Trim();
            return raw;
        }

        private static string KeepAlphanumeric(string input)
        {
            if (string.IsNullOrEmpty(input))
                return "DEF";

            var sb = new StringBuilder(input.Length);
            foreach (char c in input)
            {
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                    sb.Append(c);
            }
            return sb.Length > 0 ? sb.ToString() : "DEF";
        }

        private static string SanitizeFileComponent(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return "Default";

            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(input.Length);
            foreach (char c in input)
            {
                sb.Append(invalid.Contains(c) ? '_' : c);
            }
            return sb.ToString();
        }

        private static string SanitizeField(string input)
        {
            if (string.IsNullOrEmpty(input))
                return string.Empty;
            return input.Replace('|', '/').Replace('\r', ' ').Replace('\n', ' ');
        }

        #endregion
    }
}
