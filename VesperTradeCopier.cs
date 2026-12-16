#region Using declarations
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;
using NinjaTrader.Cbi;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.AddOns
{
    /// <summary>
    /// Execution-driven account copier for one leader and a fixed set of followers.
    ///
    /// Entries are copied only after a leader execution is confirmed. Each follower
    /// receives a market order for that execution quantity. Once the follower entry
    /// fills, this AddOn creates a local OCO bracket at the leader's target/stop
    /// prices. Leader bracket changes are propagated to working follower orders.
    /// Leader exit executions cause follower protection to be cancelled and any
    /// remaining excess follower position to be closed at market.
    /// </summary>
    public class VesperTradeCopier : AddOnBase
    {
        internal static VesperTradeCopier ActiveInstance { get; private set; }

        // ============================================================
        // DEFAULT ACCOUNT CONFIGURATION
        // Used only until a selection is saved in the GUI.
        // ============================================================
        private const string DefaultMasterSelector = "000003";
        private static readonly string[] DefaultChildSelectors = { "000005", "000006" };

        private const int GroupWindowMilliseconds = 2000;
        private const string OrderPrefix = "VTC-";

        private readonly object sync = new object();
        private readonly List<TradeGroup> tradeGroups = new List<TradeGroup>();
        private readonly HashSet<string> processedExecutions = new HashSet<string>(StringComparer.Ordinal);

        private Account[] accounts = Array.Empty<Account>();
        private Account leaderAccount;
        private Account[] followerAccounts = Array.Empty<Account>();
        private long nextGroupNumber;
        private bool isRunning;
        private bool dryRun;
        private string savedMasterSelector = DefaultMasterSelector;
        private string[] savedChildSelectors = DefaultChildSelectors.ToArray();
        private bool savedDryRun = true;
        private NTMenuItem copierMenuItem;
        private NTMenuItem newMenuItem;
        private VesperTradeCopierWindow copierWindow;

        internal bool IsRunning
        {
            get { lock (sync) return isRunning; }
        }

        internal string SavedMasterSelector
        {
            get { lock (sync) return savedMasterSelector; }
        }

        internal string[] SavedChildSelectors
        {
            get { lock (sync) return savedChildSelectors.ToArray(); }
        }

        internal bool SavedDryRun
        {
            get { lock (sync) return savedDryRun; }
        }

        internal bool IsDryRun
        {
            get { lock (sync) return dryRun; }
        }

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "Vesper Trade Copier";
                Description = "Copies confirmed leader executions and protective brackets to configured follower accounts.";
            }
            else if (State == State.Active)
            {
                Initialize();
            }
            else if (State == State.Terminated)
            {
                Unsubscribe();
                if (ActiveInstance == this)
                    ActiveInstance = null;
            }
        }

        private void Initialize()
        {
            lock (sync)
            {
                ActiveInstance = this;
                LoadConfiguration();
                Print("==================================================");
                Print("VESPER TRADE COPIER READY - STOPPED");
                Print("Open New > Vesper Trade Copier to select accounts and start.");
                Print("==================================================");
            }
        }

        protected override void OnWindowCreated(Window window)
        {
            ControlCenter controlCenter = window as ControlCenter;
            if (controlCenter == null || copierMenuItem != null)
                return;

            newMenuItem = controlCenter.FindFirst("ControlCenterMenuItemNew") as NTMenuItem;
            if (newMenuItem == null)
                return;

            copierMenuItem = new NTMenuItem
            {
                Header = "Vesper Trade Copier",
                Style = Application.Current.TryFindResource("MainMenuItem") as Style
            };
            copierMenuItem.Click += OnCopierMenuClick;
            newMenuItem.Items.Add(copierMenuItem);
        }

        protected override void OnWindowDestroyed(Window window)
        {
            if (!(window is ControlCenter) || copierMenuItem == null)
                return;

            copierMenuItem.Click -= OnCopierMenuClick;
            if (newMenuItem != null && newMenuItem.Items.Contains(copierMenuItem))
                newMenuItem.Items.Remove(copierMenuItem);
            copierMenuItem = null;
            newMenuItem = null;
        }

        private void OnCopierMenuClick(object sender, RoutedEventArgs e)
        {
            if (copierWindow != null)
            {
                copierWindow.Activate();
                return;
            }

            copierWindow = new VesperTradeCopierWindow(this);
            copierWindow.Closed += delegate { copierWindow = null; };
            copierWindow.Show();
        }

        internal Account[] GetAvailableAccounts()
        {
            lock (Account.All)
                return Account.All.Where(a => a != null).OrderBy(a => a.Name).ToArray();
        }

        internal bool SaveAccountConfiguration(Account master, IEnumerable<Account> children, bool useDryRun, out string message)
        {
            Account[] childArray = children == null
                ? Array.Empty<Account>()
                : children.Where(a => a != null).Distinct().ToArray();

            lock (sync)
            {
                if (isRunning)
                {
                    message = "Stop the copier before changing its account mapping.";
                    return false;
                }
                if (master == null)
                {
                    message = "Select a master account.";
                    return false;
                }
                if (childArray.Length == 0)
                {
                    message = "Select at least one child account.";
                    return false;
                }
                if (childArray.Contains(master))
                {
                    message = "The master account cannot also be a child account.";
                    return false;
                }

                savedMasterSelector = master.Name;
                savedChildSelectors = childArray.Select(a => a.Name).ToArray();
                savedDryRun = useDryRun;
                try
                {
                    SaveConfiguration();
                    message = "Account mapping saved.";
                    return true;
                }
                catch (Exception ex)
                {
                    message = "Could not save configuration: " + ex.Message;
                    Print("[VTC CONFIG ERROR] " + message);
                    return false;
                }
            }
        }

        internal bool StartCopying(Account master, IEnumerable<Account> children, bool useDryRun, out string message)
        {
            Account[] childArray = children == null
                ? Array.Empty<Account>()
                : children.Where(a => a != null).Distinct().ToArray();

            lock (sync)
            {
                if (isRunning)
                {
                    message = "The copier is already running.";
                    return false;
                }

                if (!SaveAccountConfiguration(master, childArray, useDryRun, out message))
                    return false;

                leaderAccount = master;
                followerAccounts = childArray;
                accounts = new[] { leaderAccount }.Concat(followerAccounts).Distinct().ToArray();
                dryRun = useDryRun;

                if (HasStartupExposure())
                {
                    leaderAccount = null;
                    followerAccounts = Array.Empty<Account>();
                    accounts = Array.Empty<Account>();
                    dryRun = false;
                    message = "Start requires every selected account to be flat and free of active orders.";
                    return false;
                }

                tradeGroups.Clear();
                processedExecutions.Clear();
                nextGroupNumber = 0;
                Subscribe();
                isRunning = true;
                Print("==================================================");
                Print("VESPER TRADE COPIER ACTIVE");
                Print("Mode: " + (dryRun ? "DRY RUN - LOG ONLY" : "LIVE ORDER EXECUTION"));
                PrintRoleStatus();
                Print("==================================================");
                message = dryRun
                    ? "Dry run started. Planned follower actions will only be logged."
                    : "Live copier started. New master executions will be copied.";
                return true;
            }
        }

        internal bool StopCopying(out string message)
        {
            lock (sync)
            {
                if (!isRunning)
                {
                    message = "The copier is already stopped.";
                    return true;
                }
                if (!dryRun && HasManagedActivity())
                {
                    message = "Cannot stop while a copied trade or copier order is active. Flatten the selected accounts first.";
                    return false;
                }

                Unsubscribe();
                message = "Copier stopped.";
                Print("[VTC] Copier stopped by user.");
                return true;
            }
        }

        private void Subscribe()
        {
            foreach (Account account in accounts)
            {
                account.OrderUpdate += OnOrderUpdate;
                account.ExecutionUpdate += OnExecutionUpdate;
            }
        }

        private void Unsubscribe()
        {
            lock (sync)
            {
                foreach (Account account in accounts)
                {
                    if (account == null)
                        continue;

                    account.OrderUpdate -= OnOrderUpdate;
                    account.ExecutionUpdate -= OnExecutionUpdate;
                }

                accounts = Array.Empty<Account>();
                followerAccounts = Array.Empty<Account>();
                leaderAccount = null;
                tradeGroups.Clear();
                processedExecutions.Clear();
                isRunning = false;
                dryRun = false;
            }
        }

        private void OnOrderUpdate(object sender, OrderEventArgs e)
        {
            if (e?.Order == null)
                return;

            lock (sync)
            {
                if (IsLeader(e.Order.Account))
                    HandleLeaderOrderUpdate(e.Order);
                else if (IsFollower(e.Order.Account) && IsCopierOrder(e.Order))
                    HandleFollowerOrderUpdate(e.Order);
            }
        }

        private void HandleLeaderOrderUpdate(Order order)
        {
            TradeGroup group = FindGroupContaining(order);

            if (group == null)
            {
                if (Order.IsTerminalState(order.OrderState))
                    return;

                group = FindCandidateGroup(order);
                if (group == null)
                {
                    group = new TradeGroup
                    {
                        Key = (++nextGroupNumber).ToString("D6"),
                        CreatedAt = DateTime.Now,
                        Instrument = order.Instrument,
                        Quantity = order.Quantity
                    };
                    group.Orders.Add(order);
                    tradeGroups.Add(group);
                    Print("[VTC] Tracking leader group " + group.Key + " from order " + order.OrderId);
                }
                else
                {
                    group.Orders.Add(order);
                }
            }

            Order previousTarget = group.Target;
            Order previousStop = group.Stop;
            double previousTargetPrice = group.TargetPrice;
            double previousStopPrice = group.StopPrice;

            ClassifyGroup(group);

            bool bracketShapeChanged = previousTarget != group.Target || previousStop != group.Stop;
            bool targetPriceChanged = group.Target != null && previousTarget == group.Target &&
                                      previousTargetPrice > 0 && !SamePrice(previousTargetPrice, group.TargetPrice);
            bool stopPriceChanged = group.Stop != null && previousStop == group.Stop &&
                                    previousStopPrice > 0 && !SamePrice(previousStopPrice, group.StopPrice);

            if (bracketShapeChanged)
            {
                foreach (FollowerState state in group.Followers)
                    RefreshProtection(group, state, true);
            }
            else
            {
                if (targetPriceChanged)
                    ChangeFollowerPrice(group, true);
                if (stopPriceChanged)
                    ChangeFollowerPrice(group, false);
            }

            if (Order.IsTerminalState(order.OrderState))
            {
                if (order == group.Target || order == group.Stop)
                {
                    ClassifyGroup(group);
                    foreach (FollowerState state in group.Followers)
                        RefreshProtection(group, state, true);
                }

                if (order.OrderState == OrderState.Rejected)
                    Print("[VTC ERROR] Leader order rejected: " + order.OrderId);
            }
        }

        private void OnExecutionUpdate(object sender, ExecutionEventArgs e)
        {
            if (e?.Execution == null || e.Execution.Order == null || e.Quantity <= 0)
                return;

            lock (sync)
            {
                string executionKey = GetExecutionKey(e.Execution, e.Quantity, e.Price);
                if (!processedExecutions.Add(executionKey))
                    return;

                if (IsLeader(e.Execution.Account))
                    HandleLeaderExecution(e.Execution, e.Quantity, e.Price);
                else if (IsFollower(e.Execution.Account) && IsCopierOrder(e.Execution.Order))
                    HandleFollowerExecution(e.Execution, e.Quantity, e.Price);
            }
        }

        private void HandleLeaderExecution(Execution execution, int quantity, double price)
        {
            TradeGroup group = FindGroupContaining(execution.Order);
            if (group == null)
            {
                Print("[VTC ERROR] Untracked leader execution ignored: " + execution.OrderId);
                return;
            }

            ClassifyGroup(group);

            if (execution.Order == group.Entry)
            {
                group.LeaderEntryFilled += quantity;
                Print("[VTC] Leader entry fill group=" + group.Key + " qty=" + quantity + " price=" + price);

                foreach (Account follower in followerAccounts)
                    SubmitFollowerEntry(group, GetOrCreateFollower(group, follower), quantity);
                return;
            }

            if (execution.Order != group.Entry && IsOppositeAction(group.Entry, execution.Order))
            {
                group.LeaderExitFilled += quantity;
                Print("[VTC] Leader exit fill group=" + group.Key + " qty=" + quantity + " price=" + price);

                foreach (FollowerState state in group.Followers)
                {
                    if (dryRun)
                    {
                        int desiredOpen = DesiredOpenQuantity(group, state);
                        int plannedExit = Math.Max(0, state.OpenQuantity - desiredOpen);
                        Print("[VTC DRY RUN] Would cancel protection and submit follower market exit" +
                              " account=" + state.Account.Name + " group=" + group.Key +
                              " qty=" + plannedExit);
                        state.ExitFilled += plannedExit;
                        state.OpenQuantity -= plannedExit;
                        LogDryRunProtection(group, state);
                        continue;
                    }

                    state.ReconcileRequested = true;
                    CancelProtection(state);
                    TryReconcile(group, state);
                }
            }
        }

        private void SubmitFollowerEntry(TradeGroup group, FollowerState state, int quantity)
        {
            if (state.Faulted)
                return;

            if (dryRun)
            {
                state.EntryFilled += quantity;
                state.OpenQuantity += quantity;
                Print("[VTC DRY RUN] Would submit follower market entry account=" +
                      state.Account.Name + " group=" + group.Key + " action=" +
                      group.Entry.OrderAction + " qty=" + quantity);
                LogDryRunProtection(group, state);
                return;
            }

            try
            {
                string name = MakeOrderName(group, "E");
                Order order = state.Account.CreateOrder(
                    group.Instrument,
                    group.Entry.OrderAction,
                    OrderType.Market,
                    OrderEntry.Automated,
                    TimeInForce.Day,
                    quantity,
                    0,
                    0,
                    string.Empty,
                    name,
                    Core.Globals.MaxDate,
                    null);

                state.EntryOrders.Add(order);
                state.Account.Submit(new[] { order });
                Print("[VTC] Submitted follower entry account=" + state.Account.Name + " group=" + group.Key + " qty=" + quantity);
            }
            catch (Exception ex)
            {
                state.Faulted = true;
                Print("[VTC ERROR] Follower entry submission failed account=" + state.Account.Name + " group=" + group.Key + ": " + ex.Message);
            }
        }

        private void HandleFollowerExecution(Execution execution, int quantity, double price)
        {
            TradeGroup group;
            FollowerState state;
            if (!TryFindFollowerOrder(execution.Order, out group, out state))
            {
                Print("[VTC ERROR] Copier execution could not be mapped: " + execution.OrderId);
                return;
            }

            if (state.EntryOrders.Contains(execution.Order))
            {
                state.EntryFilled += quantity;
                state.OpenQuantity += quantity;
                Print("[VTC] Follower entry fill account=" + state.Account.Name + " group=" + group.Key + " qty=" + quantity + " price=" + price);
                state.ReconcileRequested = state.OpenQuantity > DesiredOpenQuantity(group, state);
                if (state.ReconcileRequested)
                    TryReconcile(group, state);
                else
                    RefreshProtection(group, state, false);
                return;
            }

            if (execution.Order == state.TargetOrder || execution.Order == state.StopOrder ||
                state.SyncExitOrders.Contains(execution.Order))
            {
                state.ExitFilled += quantity;
                state.OpenQuantity = Math.Max(0, state.OpenQuantity - quantity);
                Print("[VTC] Follower exit fill account=" + state.Account.Name + " group=" + group.Key + " qty=" + quantity + " open=" + state.OpenQuantity);

                if (execution.Order == state.TargetOrder || execution.Order == state.StopOrder)
                    CancelProtection(state);

                state.ReconcileRequested = state.OpenQuantity > DesiredOpenQuantity(group, state);
                TryReconcile(group, state);
                if (!state.ReconcileRequested)
                    RefreshProtection(group, state, true);
            }
        }

        private void HandleFollowerOrderUpdate(Order order)
        {
            TradeGroup group;
            FollowerState state;
            if (!TryFindFollowerOrder(order, out group, out state))
                return;

            if (order.OrderState == OrderState.Rejected)
            {
                state.Faulted = true;
                Print("[VTC ERROR] Follower order rejected account=" + state.Account.Name +
                      " group=" + group.Key + " name=" + order.Name +
                      ". Automation for this follower trade is stopped; reconcile it manually.");

                if (order == state.TargetOrder || order == state.StopOrder)
                    CancelProtection(state);
                return;
            }

            // Account order updates normally report Filled before the matching
            // execution callback. Position accounting and any follow-up orders
            // must wait for that execution or a duplicate close can be sent.
            if (order.OrderState == OrderState.Filled)
                return;

            if (order.OrderState == OrderState.Unknown)
            {
                state.Faulted = true;
                Print("[VTC ERROR] Follower order entered Unknown state account=" +
                      state.Account.Name + " group=" + group.Key +
                      ". Reconcile it manually.");
                CancelProtection(state);
                return;
            }

            if (Order.IsTerminalState(order.OrderState))
            {
                TryReconcile(group, state);

                if (!state.ReconcileRequested && state.OpenQuantity > 0 &&
                    (order == state.TargetOrder || order == state.StopOrder))
                    RefreshProtection(group, state, false);
            }
            else if (!state.Faulted && !state.ReconcileRequested && state.OpenQuantity > 0 &&
                     (order == state.TargetOrder || order == state.StopOrder))
            {
                ResizeProtection(state);
                SyncFollowerPrice(group, state, order == state.TargetOrder);
            }
        }

        private void TryReconcile(TradeGroup group, FollowerState state)
        {
            if (dryRun)
            {
                LogDryRunProtection(group, state);
                return;
            }

            if (state.Faulted || !state.ReconcileRequested || HasActiveProtection(state) || HasActiveSyncExit(state))
                return;

            int excess = state.OpenQuantity - DesiredOpenQuantity(group, state);
            if (excess <= 0)
            {
                state.ReconcileRequested = false;
                if (state.OpenQuantity > 0)
                    RefreshProtection(group, state, false);
                return;
            }

            try
            {
                OrderAction action = IsLongEntry(group.Entry.OrderAction)
                    ? OrderAction.Sell
                    : OrderAction.BuyToCover;
                Order order = state.Account.CreateOrder(
                    group.Instrument,
                    action,
                    OrderType.Market,
                    OrderEntry.Automated,
                    TimeInForce.Day,
                    excess,
                    0,
                    0,
                    string.Empty,
                    MakeOrderName(group, "X"),
                    Core.Globals.MaxDate,
                    null);

                state.SyncExitOrders.Add(order);
                state.Account.Submit(new[] { order });
                Print("[VTC] Submitted follower sync exit account=" + state.Account.Name + " group=" + group.Key + " qty=" + excess);
            }
            catch (Exception ex)
            {
                state.Faulted = true;
                Print("[VTC ERROR] Sync exit failed account=" + state.Account.Name + " group=" + group.Key + ": " + ex.Message);
            }
        }

        private int DesiredOpenQuantity(TradeGroup group, FollowerState state)
        {
            return Math.Max(0, state.EntryFilled - group.LeaderExitFilled);
        }

        private void RefreshProtection(TradeGroup group, FollowerState state, bool forceRecreate)
        {
            if (state.Faulted || state.OpenQuantity <= 0 || state.ReconcileRequested)
                return;

            if (dryRun)
            {
                LogDryRunProtection(group, state);
                return;
            }

            bool wantsTarget = IsActiveLeaderOrder(group.Target);
            bool wantsStop = IsActiveLeaderOrder(group.Stop);

            if (!wantsTarget && !wantsStop)
            {
                CancelProtection(state);
                return;
            }

            if (forceRecreate || ProtectionShapeDiffers(state, wantsTarget, wantsStop))
            {
                CancelProtection(state);
                if (HasActiveProtection(state))
                    return;
                state.TargetOrder = null;
                state.StopOrder = null;
            }

            if (HasActiveProtection(state))
            {
                ResizeProtection(state);
                return;
            }

            SubmitProtection(group, state, wantsTarget, wantsStop);
        }

        private void SubmitProtection(TradeGroup group, FollowerState state, bool wantsTarget, bool wantsStop)
        {
            if (dryRun)
            {
                LogDryRunProtection(group, state);
                return;
            }

            if (state.OpenQuantity <= 0 || (!wantsTarget && !wantsStop))
                return;

            try
            {
                string oco = wantsTarget && wantsStop
                    ? OrderPrefix + group.Key + "-" + ShortAccount(state.Account) + "-" + Guid.NewGuid().ToString("N")
                    : string.Empty;
                OrderAction action = IsLongEntry(group.Entry.OrderAction)
                    ? OrderAction.Sell
                    : OrderAction.BuyToCover;
                var orders = new List<Order>();

                if (wantsTarget)
                {
                    state.TargetOrder = state.Account.CreateOrder(
                        group.Instrument, action, OrderType.Limit, OrderEntry.Automated,
                        group.Target.TimeInForce, state.OpenQuantity, group.Target.LimitPrice, 0,
                        oco, MakeOrderName(group, "T"), GetGtd(group.Target), null);
                    orders.Add(state.TargetOrder);
                }

                if (wantsStop)
                {
                    state.StopOrder = state.Account.CreateOrder(
                        group.Instrument, action, group.Stop.OrderType, OrderEntry.Automated,
                        group.Stop.TimeInForce, state.OpenQuantity, group.Stop.LimitPrice, group.Stop.StopPrice,
                        oco, MakeOrderName(group, "S"), GetGtd(group.Stop), null);
                    orders.Add(state.StopOrder);
                }

                state.Account.Submit(orders);
                Print("[VTC] Submitted protection account=" + state.Account.Name + " group=" + group.Key + " qty=" + state.OpenQuantity);
            }
            catch (Exception ex)
            {
                state.Faulted = true;
                Print("[VTC ERROR] Protection submission failed account=" + state.Account.Name + " group=" + group.Key + ": " + ex.Message);
            }
        }

        private void ResizeProtection(FollowerState state)
        {
            if (dryRun)
                return;

            var changes = new List<Order>();
            foreach (Order order in new[] { state.TargetOrder, state.StopOrder })
            {
                if (!CanChange(order) || order.Quantity == state.OpenQuantity)
                    continue;

                order.QuantityChanged = state.OpenQuantity;
                changes.Add(order);
            }

            if (changes.Count > 0)
            {
                try { state.Account.Change(changes); }
                catch (Exception ex) { Print("[VTC ERROR] Protection resize failed: " + ex.Message); }
            }
        }

        private void ChangeFollowerPrice(TradeGroup group, bool target)
        {
            foreach (FollowerState state in group.Followers)
            {
                if (dryRun && state.OpenQuantity > 0)
                {
                    Order leaderOrder = target ? group.Target : group.Stop;
                    Print("[VTC DRY RUN] Would change follower " + (target ? "target" : "stop") +
                          " account=" + state.Account.Name + " group=" + group.Key +
                          " price=" + (leaderOrder == null ? 0 : target
                              ? leaderOrder.LimitPrice : leaderOrder.StopPrice));
                    continue;
                }
                SyncFollowerPrice(group, state, target);
            }
        }

        private void LogDryRunProtection(TradeGroup group, FollowerState state)
        {
            if (!dryRun || state.OpenQuantity <= 0)
                return;

            string target = IsActiveLeaderOrder(group.Target)
                ? group.Target.LimitPrice.ToString()
                : "none";
            string stop = IsActiveLeaderOrder(group.Stop)
                ? group.Stop.StopPrice.ToString()
                : "none";
            Print("[VTC DRY RUN] Would set follower protection account=" + state.Account.Name +
                  " group=" + group.Key + " qty=" + state.OpenQuantity +
                  " target=" + target + " stop=" + stop);
        }

        private void SyncFollowerPrice(TradeGroup group, FollowerState state, bool target)
        {
            if (dryRun)
                return;

            Order order = target ? state.TargetOrder : state.StopOrder;
            Order leaderOrder = target ? group.Target : group.Stop;
            if (state.Faulted || !CanChange(order) || leaderOrder == null)
                return;

            bool needsChange = target
                ? !SamePrice(order.LimitPrice, leaderOrder.LimitPrice)
                : !SamePrice(order.StopPrice, leaderOrder.StopPrice) ||
                  (leaderOrder.OrderType == OrderType.StopLimit &&
                   !SamePrice(order.LimitPrice, leaderOrder.LimitPrice));
            if (!needsChange)
                return;

            try
            {
                if (target)
                    order.LimitPriceChanged = leaderOrder.LimitPrice;
                else
                {
                    order.StopPriceChanged = leaderOrder.StopPrice;
                    if (leaderOrder.OrderType == OrderType.StopLimit)
                        order.LimitPriceChanged = leaderOrder.LimitPrice;
                }
                state.Account.Change(new[] { order });
                Print("[VTC] Changed follower " + (target ? "target" : "stop") +
                      " account=" + state.Account.Name + " group=" + group.Key);
            }
            catch (Exception ex)
            {
                Print("[VTC ERROR] Protection price change failed: " + ex.Message);
            }
        }

        private void CancelProtection(FollowerState state)
        {
            if (dryRun)
            {
                if (state.OpenQuantity > 0)
                    Print("[VTC DRY RUN] Would cancel follower protection account=" + state.Account.Name);
                return;
            }

            var orders = new[] { state.TargetOrder, state.StopOrder }
                .Where(IsCancelable)
                .Distinct()
                .ToArray();

            if (orders.Length == 0)
                return;

            try { state.Account.Cancel(orders); }
            catch (Exception ex) { Print("[VTC ERROR] Protection cancellation failed: " + ex.Message); }
        }

        private void ClassifyGroup(TradeGroup group)
        {
            group.Entry = group.Orders.FirstOrDefault();
            if (group.Entry == null)
                return;

            group.Target = group.Orders
                .Skip(1)
                .LastOrDefault(o => IsOppositeAction(group.Entry, o) && o.OrderType == OrderType.Limit &&
                                    !Order.IsTerminalState(o.OrderState))
                ?? group.Orders.Skip(1).LastOrDefault(o =>
                    IsOppositeAction(group.Entry, o) && o.OrderType == OrderType.Limit);
            group.Stop = group.Orders
                .Skip(1)
                .LastOrDefault(o => IsOppositeAction(group.Entry, o) &&
                                    (o.OrderType == OrderType.StopMarket || o.OrderType == OrderType.StopLimit) &&
                                    !Order.IsTerminalState(o.OrderState))
                ?? group.Orders.Skip(1).LastOrDefault(o =>
                    IsOppositeAction(group.Entry, o) &&
                    (o.OrderType == OrderType.StopMarket || o.OrderType == OrderType.StopLimit));
            group.TargetPrice = group.Target == null ? 0 : group.Target.LimitPrice;
            group.StopPrice = group.Stop == null ? 0 : group.Stop.StopPrice;
        }

        private TradeGroup FindCandidateGroup(Order order)
        {
            DateTime now = DateTime.Now;
            if (!string.IsNullOrEmpty(order.Oco))
            {
                TradeGroup ocoGroup = tradeGroups
                    .Where(g => g.Instrument != null && order.Instrument != null &&
                                g.Instrument.FullName == order.Instrument.FullName)
                    .FirstOrDefault(g => g.Orders.Any(o => !string.IsNullOrEmpty(o.Oco) && o.Oco == order.Oco));
                if (ocoGroup != null)
                    return ocoGroup;
            }

            TradeGroup openGroup = tradeGroups
                .Where(g => g.Instrument != null && order.Instrument != null &&
                            g.Instrument.FullName == order.Instrument.FullName)
                .Where(g => g.Entry != null && IsOppositeAction(g.Entry, order))
                .Where(g => g.LeaderEntryFilled > g.LeaderExitFilled)
                .OrderByDescending(g => g.CreatedAt)
                .FirstOrDefault();

            if (openGroup != null)
                return openGroup;

            return tradeGroups
                .Where(g => g.Instrument != null && order.Instrument != null &&
                            g.Instrument.FullName == order.Instrument.FullName)
                .Where(g => g.Quantity == order.Quantity)
                .Where(g => (now - g.CreatedAt).TotalMilliseconds <= GroupWindowMilliseconds)
                .Where(g => g.Orders.Count < 3)
                .FirstOrDefault(g => g.Orders.Count > 0 && IsOppositeAction(g.Orders[0], order));
        }

        private TradeGroup FindGroupContaining(Order order)
        {
            return tradeGroups.FirstOrDefault(g => g.Orders.Contains(order));
        }

        private FollowerState GetOrCreateFollower(TradeGroup group, Account account)
        {
            FollowerState state = group.Followers.FirstOrDefault(f => f.Account == account);
            if (state != null)
                return state;

            state = new FollowerState { Account = account };
            group.Followers.Add(state);
            return state;
        }

        private bool TryFindFollowerOrder(Order order, out TradeGroup group, out FollowerState state)
        {
            foreach (TradeGroup candidateGroup in tradeGroups)
            {
                foreach (FollowerState candidateState in candidateGroup.Followers)
                {
                    if (candidateState.EntryOrders.Contains(order) ||
                        candidateState.SyncExitOrders.Contains(order) ||
                        candidateState.TargetOrder == order || candidateState.StopOrder == order)
                    {
                        group = candidateGroup;
                        state = candidateState;
                        return true;
                    }
                }
            }

            group = null;
            state = null;
            return false;
        }

        private bool ProtectionShapeDiffers(FollowerState state, bool wantsTarget, bool wantsStop)
        {
            return wantsTarget != IsActiveOrder(state.TargetOrder) ||
                   wantsStop != IsActiveOrder(state.StopOrder);
        }

        private bool HasActiveProtection(FollowerState state)
        {
            return IsActiveOrder(state.TargetOrder) || IsActiveOrder(state.StopOrder);
        }

        private bool HasActiveSyncExit(FollowerState state)
        {
            return state.SyncExitOrders.Any(IsActiveOrder);
        }

        private bool IsActiveLeaderOrder(Order order)
        {
            return order != null && !Order.IsTerminalState(order.OrderState);
        }

        private bool IsActiveOrder(Order order)
        {
            return order != null && !Order.IsTerminalState(order.OrderState);
        }

        private bool IsCancelable(Order order)
        {
            return IsActiveOrder(order) && order.OrderState != OrderState.CancelPending &&
                   order.OrderState != OrderState.CancelSubmitted;
        }

        private bool CanChange(Order order)
        {
            return order != null && (order.OrderState == OrderState.Accepted ||
                                     order.OrderState == OrderState.Working);
        }

        private bool IsOppositeAction(Order entry, Order candidate)
        {
            if (entry == null || candidate == null)
                return false;
            return IsLongEntry(entry.OrderAction)
                ? candidate.OrderAction == OrderAction.Sell
                : candidate.OrderAction == OrderAction.BuyToCover || candidate.OrderAction == OrderAction.Buy;
        }

        private bool IsLongEntry(OrderAction action)
        {
            return action == OrderAction.Buy;
        }

        private bool IsCopierOrder(Order order)
        {
            return order != null && !string.IsNullOrEmpty(order.Name) &&
                   order.Name.StartsWith(OrderPrefix, StringComparison.Ordinal);
        }

        private bool IsLeader(Account account)
        {
            return account != null && leaderAccount != null && account == leaderAccount;
        }

        private bool IsFollower(Account account)
        {
            return account != null && followerAccounts.Contains(account);
        }

        private string Normalize(string value)
        {
            return value == null
                ? string.Empty
                : new string(value.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        }

        private string MakeOrderName(TradeGroup group, string role)
        {
            return OrderPrefix + group.Key + "-" + role;
        }

        private string ShortAccount(Account account)
        {
            string normalized = Normalize(account.Name);
            return normalized.Length <= 8 ? normalized : normalized.Substring(normalized.Length - 8);
        }

        private string GetExecutionKey(Execution execution, int quantity, double price)
        {
            if (!string.IsNullOrEmpty(execution.ExecutionId))
                return Normalize(execution.Account?.Name) + "|" + execution.ExecutionId;

            return Normalize(execution.Account?.Name) + "|" + execution.OrderId + "|" +
                   execution.Time.Ticks + "|" + quantity + "|" + price;
        }

        private DateTime GetGtd(Order order)
        {
            return order != null && order.TimeInForce == TimeInForce.Gtd
                ? order.Gtd
                : Core.Globals.MaxDate;
        }

        private bool SamePrice(double a, double b)
        {
            return Math.Abs(a - b) < 0.0000001;
        }

        private void PrintRoleStatus()
        {
            Print("Master: " + (leaderAccount == null ? "NOT SELECTED" : leaderAccount.Name));
            foreach (Account follower in followerAccounts)
                Print("Child: " + follower.Name);
        }

        private string ConfigurationPath
        {
            get { return Path.Combine(Core.Globals.UserDataDir, "VesperTradeCopier.xml"); }
        }

        private void LoadConfiguration()
        {
            try
            {
                if (!File.Exists(ConfigurationPath))
                    return;

                XDocument document = XDocument.Load(ConfigurationPath);
                XElement root = document.Element("VesperTradeCopier");
                if (root == null)
                    return;

                string master = (string)root.Element("Master");
                bool parsedDryRun;
                string dryRunValue = (string)root.Element("DryRun");
                string[] children = root.Element("Children") == null
                    ? Array.Empty<string>()
                    : root.Element("Children").Elements("Account")
                        .Select(e => (string)e)
                        .Where(name => !string.IsNullOrWhiteSpace(name))
                        .ToArray();

                if (!string.IsNullOrWhiteSpace(master))
                    savedMasterSelector = master;
                if (children.Length > 0)
                    savedChildSelectors = children;
                if (bool.TryParse(dryRunValue, out parsedDryRun))
                    savedDryRun = parsedDryRun;
            }
            catch (Exception ex)
            {
                Print("[VTC CONFIG ERROR] Could not load saved settings: " + ex.Message);
            }
        }

        private void SaveConfiguration()
        {
            XDocument document = new XDocument(
                new XElement("VesperTradeCopier",
                    new XElement("Master", savedMasterSelector),
                    new XElement("DryRun", savedDryRun),
                    new XElement("Children",
                        savedChildSelectors.Select(name => new XElement("Account", name)))));
            document.Save(ConfigurationPath);
        }

        private bool HasManagedActivity()
        {
            if (tradeGroups.Any(g =>
                g.LeaderEntryFilled > g.LeaderExitFilled ||
                g.Followers.Any(f => f.OpenQuantity > 0 ||
                    f.EntryOrders.Any(IsActiveOrder) ||
                    f.SyncExitOrders.Any(IsActiveOrder) ||
                    IsActiveOrder(f.TargetOrder) || IsActiveOrder(f.StopOrder))))
                return true;

            foreach (Account account in accounts)
            {
                lock (account.Orders)
                {
                    if (account.Orders.Any(o => IsCopierOrder(o) && IsActiveOrder(o)))
                        return true;
                }
            }
            return false;
        }

        private bool HasStartupExposure()
        {
            foreach (Account account in new[] { leaderAccount }.Concat(followerAccounts))
            {
                lock (account.Positions)
                {
                    if (account.Positions.Any(p => p != null && p.MarketPosition != MarketPosition.Flat))
                    {
                        Print("[VTC STARTUP CHECK] Open position found on " + account.Name);
                        return true;
                    }
                }

                lock (account.Orders)
                {
                    if (account.Orders.Any(o => o != null && !Order.IsTerminalState(o.OrderState)))
                    {
                        Print("[VTC STARTUP CHECK] Active order found on " + account.Name);
                        return true;
                    }
                }
            }

            return false;
        }

        private sealed class TradeGroup
        {
            public string Key { get; set; }
            public DateTime CreatedAt { get; set; }
            public Instrument Instrument { get; set; }
            public int Quantity { get; set; }
            public List<Order> Orders { get; } = new List<Order>();
            public Order Entry { get; set; }
            public Order Target { get; set; }
            public Order Stop { get; set; }
            public double TargetPrice { get; set; }
            public double StopPrice { get; set; }
            public int LeaderEntryFilled { get; set; }
            public int LeaderExitFilled { get; set; }
            public List<FollowerState> Followers { get; } = new List<FollowerState>();
        }

        private sealed class FollowerState
        {
            public Account Account { get; set; }
            public List<Order> EntryOrders { get; } = new List<Order>();
            public List<Order> SyncExitOrders { get; } = new List<Order>();
            public Order TargetOrder { get; set; }
            public Order StopOrder { get; set; }
            public int EntryFilled { get; set; }
            public int ExitFilled { get; set; }
            public int OpenQuantity { get; set; }
            public bool ReconcileRequested { get; set; }
            public bool Faulted { get; set; }
        }
    }

    /// <summary>
    /// Small Control Center window for selecting accounts and controlling the copier.
    /// Built in C# so the file can be pasted directly into the NinjaScript Editor.
    /// </summary>
    public sealed class VesperTradeCopierWindow : NTWindow
    {
        private readonly VesperTradeCopier copier;
        private readonly ComboBox masterSelector;
        private readonly CheckBox dryRunCheck;
        private readonly StackPanel childList;
        private readonly TextBlock stateText;
        private readonly TextBlock messageText;
        private readonly Button refreshButton;
        private readonly Button saveButton;
        private readonly Button startButton;
        private readonly Button stopButton;
        private readonly List<CheckBox> childChecks = new List<CheckBox>();

        public VesperTradeCopierWindow()
            : this(VesperTradeCopier.ActiveInstance)
        {
        }

        public VesperTradeCopierWindow(VesperTradeCopier copier)
        {
            this.copier = copier;
            Caption = "Vesper Trade Copier";
            Width = 540;
            Height = 570;
            MinWidth = 480;
            MinHeight = 500;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            Grid root = new Grid { Margin = new Thickness(18) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock heading = new TextBlock
            {
                Text = "Vesper Trade Copier",
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 6)
            };
            Grid.SetRow(heading, 0);
            root.Children.Add(heading);

            StackPanel statusPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 16)
            };
            statusPanel.Children.Add(new TextBlock
            {
                Text = "Status: ",
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            stateText = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.Bold
            };
            statusPanel.Children.Add(stateText);
            dryRunCheck = new CheckBox
            {
                Content = "Dry run (log only)",
                IsChecked = copier == null || copier.SavedDryRun,
                Margin = new Thickness(28, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "When enabled, no follower orders are submitted, changed, or cancelled."
            };
            statusPanel.Children.Add(dryRunCheck);
            Grid.SetRow(statusPanel, 1);
            root.Children.Add(statusPanel);

            Grid masterGrid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
            masterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(125) });
            masterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            masterGrid.Children.Add(new TextBlock
            {
                Text = "Master account",
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.SemiBold
            });
            masterSelector = new ComboBox
            {
                DisplayMemberPath = "Name",
                MinHeight = 28,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            masterSelector.SelectionChanged += delegate { UpdateChildAvailability(); };
            Grid.SetColumn(masterSelector, 1);
            masterGrid.Children.Add(masterSelector);
            Grid.SetRow(masterGrid, 2);
            root.Children.Add(masterGrid);

            GroupBox childrenGroup = new GroupBox
            {
                Header = "Child accounts",
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 14)
            };
            childList = new StackPanel();
            childrenGroup.Content = new ScrollViewer
            {
                Content = childList,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            Grid.SetRow(childrenGroup, 3);
            root.Children.Add(childrenGroup);

            messageText = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 38,
                Margin = new Thickness(0, 0, 0, 12)
            };
            Grid.SetRow(messageText, 4);
            root.Children.Add(messageText);

            Grid buttons = new Grid();
            for (int i = 0; i < 4; i++)
                buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            refreshButton = MakeButton("Refresh", OnRefreshClick, 0);
            saveButton = MakeButton("Save", OnSaveClick, 1);
            startButton = MakeButton("Start Copier", OnStartClick, 2);
            stopButton = MakeButton("Stop Copier", OnStopClick, 3);
            buttons.Children.Add(refreshButton);
            buttons.Children.Add(saveButton);
            buttons.Children.Add(startButton);
            buttons.Children.Add(stopButton);
            Grid.SetRow(buttons, 5);
            root.Children.Add(buttons);

            Content = root;
            Loaded += delegate
            {
                if (this.copier == null)
                {
                    messageText.Text = "The Vesper Trade Copier AddOn is not active.";
                    masterSelector.IsEnabled = false;
                    dryRunCheck.IsEnabled = false;
                    refreshButton.IsEnabled = false;
                    saveButton.IsEnabled = false;
                    startButton.IsEnabled = false;
                    stopButton.IsEnabled = false;
                    return;
                }
                RefreshAccounts();
                UpdateRunningState();
            };
        }

        private Button MakeButton(string text, RoutedEventHandler handler, int column)
        {
            Button button = new Button
            {
                Content = text,
                MinHeight = 32,
                Margin = new Thickness(column == 0 ? 0 : 4, 0, column == 3 ? 0 : 4, 0),
                Padding = new Thickness(6, 2, 6, 2)
            };
            button.Click += handler;
            Grid.SetColumn(button, column);
            return button;
        }

        private void RefreshAccounts()
        {
            Account[] available = copier.GetAvailableAccounts();
            string masterName = copier.SavedMasterSelector;
            string[] childNames = copier.SavedChildSelectors;
            dryRunCheck.IsChecked = copier.SavedDryRun;

            masterSelector.ItemsSource = available;
            masterSelector.SelectedItem = FindConfiguredAccount(available, masterName);

            childList.Children.Clear();
            childChecks.Clear();
            foreach (Account account in available)
            {
                CheckBox check = new CheckBox
                {
                    Content = account.Name,
                    Tag = account,
                    IsChecked = childNames.Any(name => AccountMatches(account, name)),
                    Margin = new Thickness(2, 5, 2, 5)
                };
                childChecks.Add(check);
                childList.Children.Add(check);
            }

            messageText.Text = available.Length == 0
                ? "No NinjaTrader accounts are currently available. Connect, then click Refresh."
                : "Select one master and one or more children. Saving does not start the copier.";
            UpdateChildAvailability();
            UpdateRunningState();
        }

        private Account FindConfiguredAccount(IEnumerable<Account> available, string selector)
        {
            if (string.IsNullOrWhiteSpace(selector))
                return null;
            Account[] matches = available.Where(a => AccountMatches(a, selector)).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        private bool AccountMatches(Account account, string selector)
        {
            if (account == null || string.IsNullOrWhiteSpace(selector))
                return false;
            string accountName = NormalizeAccountName(account.Name);
            string configuredName = NormalizeAccountName(selector);
            return accountName == configuredName ||
                   accountName.EndsWith(configuredName, StringComparison.OrdinalIgnoreCase);
        }

        private string NormalizeAccountName(string value)
        {
            return value == null
                ? string.Empty
                : new string(value.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        }

        private void UpdateChildAvailability()
        {
            Account master = masterSelector.SelectedItem as Account;
            bool editable = !copier.IsRunning;
            foreach (CheckBox check in childChecks)
            {
                Account account = check.Tag as Account;
                bool isMaster = account != null && account == master;
                if (isMaster)
                    check.IsChecked = false;
                check.IsEnabled = editable && !isMaster;
            }
        }

        private Account[] SelectedChildren()
        {
            return childChecks
                .Where(c => c.IsChecked == true)
                .Select(c => c.Tag as Account)
                .Where(a => a != null)
                .ToArray();
        }

        private void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            RefreshAccounts();
        }

        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            string message;
            bool success = copier.SaveAccountConfiguration(
                masterSelector.SelectedItem as Account,
                SelectedChildren(),
                dryRunCheck.IsChecked == true,
                out message);
            ShowMessage(message, success);
            UpdateRunningState();
        }

        private void OnStartClick(object sender, RoutedEventArgs e)
        {
            string message;
            bool success = copier.StartCopying(
                masterSelector.SelectedItem as Account,
                SelectedChildren(),
                dryRunCheck.IsChecked == true,
                out message);
            ShowMessage(message, success);
            UpdateRunningState();
        }

        private void OnStopClick(object sender, RoutedEventArgs e)
        {
            string message;
            bool success = copier.StopCopying(out message);
            ShowMessage(message, success);
            UpdateRunningState();
        }

        private void ShowMessage(string message, bool success)
        {
            messageText.Text = message;
            messageText.Foreground = success ? Brushes.SeaGreen : Brushes.IndianRed;
        }

        private void UpdateRunningState()
        {
            bool running = copier.IsRunning;
            stateText.Text = running ? "RUNNING" : "STOPPED";
            if (running && copier.IsDryRun)
                stateText.Text = "RUNNING - DRY RUN";
            stateText.Foreground = running ? Brushes.SeaGreen : Brushes.IndianRed;
            masterSelector.IsEnabled = !running;
            dryRunCheck.IsEnabled = !running;
            refreshButton.IsEnabled = !running;
            saveButton.IsEnabled = !running;
            startButton.IsEnabled = !running;
            stopButton.IsEnabled = running;
            UpdateChildAvailability();
        }
    }
}
