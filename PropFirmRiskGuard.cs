using System;
using System.Globalization;
using cAlgo.API;

namespace cAlgo.Robots
{
    public enum DailyBaselineMode
    {
        MaxBalanceOrEquity = 0, // e.g. FundingPips
        BalanceOnly = 1         // e.g. FTMO
    }

    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class PropFirmRiskGuard : Robot
    {
        // ============================================================
        // 1. ACCOUNT & RESET SETTINGS
        // ============================================================
        [Parameter("Initial Account Balance ($)", DefaultValue = 100000.0, MinValue = 1000.0, Group = "1. Account & Reset")]
        public double InitialBalance { get; set; }

        [Parameter("Reset UTC Offset (FTMO=1/2, FundingPips=2/3)", DefaultValue = 2, MinValue = -12, MaxValue = 14, Group = "1. Account & Reset")]
        public int ResetUtcOffsetHours { get; set; }

        [Parameter("Daily Baseline Mode", DefaultValue = DailyBaselineMode.MaxBalanceOrEquity, Group = "1. Account & Reset")]
        public DailyBaselineMode BaselineMode { get; set; }

        // ============================================================
        // 2. DAILY LOSS & PROFIT CONTROLS (Tradovate-Style)
        // ============================================================
        [Parameter("Daily Loss Limit (%)", DefaultValue = 4.0, MinValue = 0.1, MaxValue = 20.0, Group = "2. Daily Limits")]
        public double DailyLossLimitPct { get; set; }

        [Parameter("Daily Loss Limit Fixed ($ , 0 = use %)", DefaultValue = 0.0, MinValue = 0.0, Group = "2. Daily Limits")]
        public double DailyLossLimitFixed { get; set; }

        [Parameter("Enable Daily Profit Lockout", DefaultValue = false, Group = "2. Daily Limits")]
        public bool EnableDailyProfitLockout { get; set; }

        [Parameter("Daily Profit Target (%)", DefaultValue = 3.0, MinValue = 0.1, MaxValue = 50.0, Group = "2. Daily Limits")]
        public double DailyProfitTargetPct { get; set; }

        // ============================================================
        // 3. MAX DRAWDOWN GUARDRAIL
        // ============================================================
        [Parameter("Enable Max Drawdown Guard", DefaultValue = true, Group = "3. Max Drawdown")]
        public bool EnableMaxDrawdownGuard { get; set; }

        [Parameter("Max Drawdown (%)", DefaultValue = 8.5, MinValue = 0.5, MaxValue = 50.0, Group = "3. Max Drawdown")]
        public double MaxDrawdownPct { get; set; }

        [Parameter("Trailing Drawdown (High-Water Mark)", DefaultValue = false, Group = "3. Max Drawdown")]
        public bool IsTrailingDrawdown { get; set; }

        // ============================================================
        // 4. POSITION & ORDER GUARDRAILS
        // ============================================================
        [Parameter("Max Total Open Lots (0 = unlimited)", DefaultValue = 5.0, MinValue = 0.0, Group = "4. Trade Guardrails")]
        public double MaxTotalLots { get; set; }

        [Parameter("Max Concurrent Positions (0 = unlimited)", DefaultValue = 5, MinValue = 0, Group = "4. Trade Guardrails")]
        public int MaxOpenPositions { get; set; }

        [Parameter("Auto-Attach Emergency SL (Pips, 0 = off)", DefaultValue = 0.0, MinValue = 0.0, Group = "4. Trade Guardrails")]
        public double EmergencyStopLossPips { get; set; }

        // ============================================================
        // 5. SESSION / WEEKEND AUTO-FLATTEN (Optional)
        // ============================================================
        [Parameter("Flatten Before Daily Rollover", DefaultValue = false, Group = "5. Session Rules")]
        public bool FlattenBeforeRollover { get; set; }

        [Parameter("Rollover Flatten Time UTC (HH:mm)", DefaultValue = "21:40", Group = "5. Session Rules")]
        public string RolloverFlattenUtc { get; set; }

        [Parameter("Enable Friday Weekend Flatten", DefaultValue = false, Group = "5. Session Rules")]
        public bool EnableWeekendFlatten { get; set; }

        [Parameter("Weekend Flatten Time UTC (Friday HH:mm)", DefaultValue = "20:45", Group = "5. Session Rules")]
        public string WeekendFlattenUtc { get; set; }

        // ============================================================
        // 6. DISPLAY
        // ============================================================
        [Parameter("Show On-Chart HUD", DefaultValue = true, Group = "6. Display")]
        public bool ShowHud { get; set; }

        private const string KeyDayDate = "pfrg_day_date";
        private const string KeyDailyBaseline = "pfrg_daily_baseline";
        private const string KeyLockedOut = "pfrg_locked_out";
        private const string KeyLockReason = "pfrg_lock_reason";
        private const string KeyHighWaterMark = "pfrg_hwm";

        private string _currentPlatformDate = "";
        private double _dailyBaseline;
        private double _highWaterMark;
        private bool _isLockedOut;
        private string _lockReason = "";
        private bool _isFlattening;

        protected override void OnStart()
        {
            LoadState();
            CheckAndResetDailySession();

            Positions.Opened += OnPositionOpened;
            PendingOrders.Created += OnPendingOrderCreated;

            // 1-second timer ensures checks run even when market ticks are slow
            Timer.Start(1);

            Print("PropFirmRiskGuard started. Day={0}, Baseline={1:F2}, Locked={2}",
                _currentPlatformDate, _dailyBaseline, _isLockedOut);

            EvaluateRiskRules();
            UpdateHud();
        }

        protected override void OnTick()
        {
            EvaluateRiskRules();
        }

        protected override void OnTimer()
        {
            CheckAndResetDailySession();
            EvaluateRiskRules();
            UpdateHud();
        }

        protected override void OnStop()
        {
            SaveState();
            LocalStorage.Flush(LocalStorageScope.Instance);
        }

        private void OnPositionOpened(PositionOpenedEventArgs args)
        {
            var pos = args.Position;

            if (_isLockedOut)
            {
                Print("LOCKOUT ACTIVE ({0}): Closing unauthorized position {1} ({2}).",
                    _lockReason, pos.Id, pos.SymbolName);
                ClosePositionAsync(pos);
                return;
            }

            if (MaxOpenPositions > 0 && Positions.Count > MaxOpenPositions)
            {
                Print("GUARDRAIL: Max open positions ({0}) exceeded. Closing {1}.", MaxOpenPositions, pos.Id);
                ClosePositionAsync(pos);
                return;
            }

            if (MaxTotalLots > 0)
            {
                double totalLots = GetTotalOpenLots();
                if (totalLots > MaxTotalLots + 1e-6)
                {
                    Print("GUARDRAIL: Total open lots ({0:F2}) exceeds max ({1:F2}). Closing {2}.",
                        totalLots, MaxTotalLots, pos.Id);
                    ClosePositionAsync(pos);
                    return;
                }
            }

            if (EmergencyStopLossPips > 0 && !pos.StopLoss.HasValue)
            {
                var sym = Symbols.GetSymbol(pos.SymbolName);
                if (sym != null)
                {
                    double slDistance = EmergencyStopLossPips * sym.PipSize;
                    double slPrice = pos.TradeType == TradeType.Buy
                        ? pos.EntryPrice - slDistance
                        : pos.EntryPrice + slDistance;
                    slPrice = Math.Round(slPrice, sym.Digits);

                    Print("GUARDRAIL: Attaching emergency SL at {0} ({1} pips) to position {2}.",
                        slPrice, EmergencyStopLossPips, pos.Id);
                    ModifyPositionAsync(pos, slPrice, pos.TakeProfit);
                }
            }
        }

        private void OnPendingOrderCreated(PendingOrderCreatedEventArgs args)
        {
            if (_isLockedOut)
            {
                Print("LOCKOUT ACTIVE ({0}): Cancelling pending order {1}.", _lockReason, args.PendingOrder.Id);
                CancelPendingOrderAsync(args.PendingOrder);
            }
        }

        private void EvaluateRiskRules()
        {
            if (_isFlattening)
                return;

            double equity = Account.Equity;
            double balance = Account.Balance;

            if (IsTrailingDrawdown && Math.Max(balance, equity) > _highWaterMark)
            {
                _highWaterMark = Math.Max(balance, equity);
                SaveState();
            }

            if (_isLockedOut)
            {
                if (Positions.Count > 0 || PendingOrders.Count > 0)
                    FlattenAll(_lockReason);
                return;
            }

            double dailyLossAllowed = DailyLossLimitFixed > 0
                ? DailyLossLimitFixed
                : _dailyBaseline * (DailyLossLimitPct / 100.0);

            double dailyFloor = _dailyBaseline - dailyLossAllowed;
            if (equity <= dailyFloor)
            {
                TriggerLockout(string.Format(CultureInfo.InvariantCulture,
                    "Daily Loss Limit Hit (Equity {0:F2} <= Floor {1:F2})", equity, dailyFloor));
                return;
            }

            if (EnableDailyProfitLockout)
            {
                double dailyTarget = _dailyBaseline * (DailyProfitTargetPct / 100.0);
                double dailyCeiling = _dailyBaseline + dailyTarget;
                if (equity >= dailyCeiling)
                {
                    TriggerLockout(string.Format(CultureInfo.InvariantCulture,
                        "Daily Profit Target Hit (Equity {0:F2} >= Target {1:F2})", equity, dailyCeiling));
                    return;
                }
            }

            if (EnableMaxDrawdownGuard)
            {
                double reference = IsTrailingDrawdown ? _highWaterMark : InitialBalance;
                double maxLossFloor = reference - (InitialBalance * (MaxDrawdownPct / 100.0));
                if (equity <= maxLossFloor)
                {
                    TriggerLockout(string.Format(CultureInfo.InvariantCulture,
                        "Max Drawdown Guard Hit (Equity {0:F2} <= Floor {1:F2})", equity, maxLossFloor));
                    return;
                }
            }

            DateTime utcNow = Server.TimeInUtc;
            if (FlattenBeforeRollover && TryParseTime(RolloverFlattenUtc, out TimeSpan rolloverTs))
            {
                if (utcNow.TimeOfDay >= rolloverTs && utcNow.TimeOfDay < rolloverTs.Add(TimeSpan.FromMinutes(2)))
                {
                    if (Positions.Count > 0 || PendingOrders.Count > 0)
                        FlattenAll("Pre-Rollover Flatten");
                }
            }

            if (EnableWeekendFlatten && utcNow.DayOfWeek == DayOfWeek.Friday &&
                TryParseTime(WeekendFlattenUtc, out TimeSpan weekendTs))
            {
                if (utcNow.TimeOfDay >= weekendTs)
                {
                    TriggerLockout("Friday Weekend Flatten & Lockout");
                }
            }
        }

        private void CheckAndResetDailySession()
        {
            DateTime platformNow = Server.TimeInUtc.AddHours(ResetUtcOffsetHours);
            string todayStr = platformNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (_currentPlatformDate != todayStr)
            {
                _currentPlatformDate = todayStr;
                _dailyBaseline = ComputeDailyBaseline();
                _isLockedOut = false;
                _lockReason = "";

                SaveState();
                LocalStorage.Flush(LocalStorageScope.Instance);

                Print("New Session Day ({0}). Daily Baseline reset to {1:F2}. Lockout cleared.",
                    _currentPlatformDate, _dailyBaseline);
            }
        }

        private double ComputeDailyBaseline()
        {
            return BaselineMode == DailyBaselineMode.BalanceOnly
                ? Account.Balance
                : Math.Max(Account.Balance, Account.Equity);
        }

        private void TriggerLockout(string reason)
        {
            _isLockedOut = true;
            _lockReason = reason;
            SaveState();
            LocalStorage.Flush(LocalStorageScope.Instance);

            Print("!!! RISK GUARD LOCKOUT TRIGGERED: {0} !!!", reason);
            FlattenAll(reason);
        }

        private void FlattenAll(string reason)
        {
            _isFlattening = true;
            try
            {
                foreach (var order in PendingOrders)
                {
                    CancelPendingOrderAsync(order);
                }
                foreach (var pos in Positions)
                {
                    ClosePositionAsync(pos);
                }
                Print("FlattenAll executed ({0}). Closed {1} positions, cancelled {2} orders.",
                    reason, Positions.Count, PendingOrders.Count);
            }
            finally
            {
                _isFlattening = false;
            }
        }

        private double GetTotalOpenLots()
        {
            double total = 0;
            foreach (var pos in Positions)
            {
                var sym = Symbols.GetSymbol(pos.SymbolName);
                if (sym != null)
                    total += sym.VolumeInUnitsToQuantity(pos.VolumeInUnits);
            }
            return total;
        }

        private void LoadState()
        {
            _currentPlatformDate = LocalStorage.GetString(KeyDayDate) ?? "";
            if (double.TryParse(LocalStorage.GetString(KeyDailyBaseline), NumberStyles.Any, CultureInfo.InvariantCulture, out double b) && b > 0)
                _dailyBaseline = b;
            else
                _dailyBaseline = ComputeDailyBaseline();

            if (double.TryParse(LocalStorage.GetString(KeyHighWaterMark), NumberStyles.Any, CultureInfo.InvariantCulture, out double hwm) && hwm > 0)
                _highWaterMark = hwm;
            else
                _highWaterMark = Math.Max(InitialBalance, Math.Max(Account.Balance, Account.Equity));

            _isLockedOut = LocalStorage.GetString(KeyLockedOut) == "true";
            _lockReason = LocalStorage.GetString(KeyLockReason) ?? "";
        }

        private void SaveState()
        {
            LocalStorage.SetString(KeyDayDate, _currentPlatformDate);
            LocalStorage.SetString(KeyDailyBaseline, _dailyBaseline.ToString(CultureInfo.InvariantCulture));
            LocalStorage.SetString(KeyHighWaterMark, _highWaterMark.ToString(CultureInfo.InvariantCulture));
            LocalStorage.SetString(KeyLockedOut, _isLockedOut ? "true" : "false");
            LocalStorage.SetString(KeyLockReason, _lockReason ?? "");
        }

        private static bool TryParseTime(string hhmm, out TimeSpan ts)
        {
            return TimeSpan.TryParseExact(hhmm?.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out ts);
        }

        private void UpdateHud()
        {
            if (!ShowHud)
                return;

            double equity = Account.Equity;
            double dailyPnl = equity - _dailyBaseline;
            double dailyPnlPct = _dailyBaseline > 0 ? (dailyPnl / _dailyBaseline) * 100.0 : 0.0;
            double dailyLossAllowed = DailyLossLimitFixed > 0
                ? DailyLossLimitFixed
                : _dailyBaseline * (DailyLossLimitPct / 100.0);
            double dailyFloor = _dailyBaseline - dailyLossAllowed;
            double bufferLeft = equity - dailyFloor;

            string status = _isLockedOut ? $"LOCKED OUT ({_lockReason})" : "ACTIVE";
            string text =
                $"=== Prop Firm Risk Guard ===\n" +
                $"Status:        {status}\n" +
                $"Session Day:   {_currentPlatformDate} (UTC+{ResetUtcOffsetHours})\n" +
                $"Baseline:      ${_dailyBaseline:N2} ({BaselineMode})\n" +
                $"Equity:        ${equity:N2} ({dailyPnl:+0.00;-0.00;0.00} / {dailyPnlPct:+0.00;-0.00;0.00}%)\n" +
                $"Daily Floor:   ${dailyFloor:N2} (Buffer: ${bufferLeft:N2})\n" +
                $"Open Lots:     {GetTotalOpenLots():F2} / {(MaxTotalLots > 0 ? MaxTotalLots.ToString("F2") : "∞")}";

            Chart.DrawStaticText("PropFirmRiskGuardHUD", text, VerticalAlignment.Top, HorizontalAlignment.Left,
                _isLockedOut ? Color.Red : Color.LimeGreen);
        }
    }
}
