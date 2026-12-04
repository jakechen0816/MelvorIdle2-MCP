using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Melvor2Bridge
{
    /// <summary>
    /// Autonomous in-game Action Plan / Queue Scheduler.
    ///
    /// Executes an ordered sequence of instant and continuous game operations
    /// based on duration, exact action/kill/dungeon counts (via GameEventBus &
    /// Combat event hooks), bank item targets, skill level targets, quest step
    /// completion, or resource exhaustion — without requiring the LLM Agent to
    /// remain connected or running.
    ///
    /// Persists plan definition, live progress, and step execution history to:
    ///   %APPDATA%\Games By Malcs\Melvor Idle 2\melvor2_plan.json
    /// </summary>
    internal static class PlanScheduler
    {
        private static readonly object LockObj = new object();
        private static bool _loopStarted;
        private static WeakReference _hookedGameRef;

        // Active plan state
        private static PlanState _state = new PlanState();

        // Runtime-only tracking for the currently executing step
        private static bool _stepDispatched;
        private static DateTime _stepStartedUtc;
        private static int _stepActionCount;
        private static int _stepSubActionCount;
        private static int _stepKillCount;
        private static int _stepDungeonCount;
        private static Dictionary<string, int> _stepStartItems = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static string _expectedEntity;
        private static string _expectedActionId;
        private static int _retryCount;
        private static DateTime _lastPersistUtc = DateTime.MinValue;
        private static DateTime _lastDiskCheckUtc = DateTime.MinValue;
        private static DateTime _lastSeenPlanFileMtimeUtc = DateTime.MinValue;

        // Runtime proactive auto-eat & HP safety guard (for Agility / Thieving / Combat)
        private static bool _proactiveEatEnabled;
        private static int _proactiveTargetHp;
        private static int _proactiveAbortHp;
        private static int _proactiveMinFoodQty;
        private static bool _proactiveStopOnLowFood = true;
        private static int _proactiveEatCount;
        private static int _activeCourseMaxHit;
        private static int _inHealthHandler;

        internal static string PlanFilePath => Path.Combine(Bridge.DataFolder, "melvor2_plan.json");

        public static void StartBackgroundLoop()
        {
            lock (LockObj)
            {
                if (_loopStarted) return;
                _loopStarted = true;
            }

            LoadStateFromDisk();

            var t = new Thread(TickLoop)
            {
                IsBackground = true,
                Name = "Melvor2PlanScheduler"
            };
            t.Start();
            Bridge.Log("PlanScheduler background loop started");
        }

        public static void OnGameAttached(object game)
        {
            if (game == null) return;
            lock (LockObj)
            {
                if (_hookedGameRef != null && _hookedGameRef.IsAlive && ReferenceEquals(_hookedGameRef.Target, game))
                    return;
                _hookedGameRef = new WeakReference(game);
            }
            HookGameEvents(game);
        }

        // ------------------------------------------------------------------
        // Event hooks (exact action, kill, and dungeon completion counters)
        // ------------------------------------------------------------------

        private static void HookGameEvents(object game)
        {
            try
            {
                // 1. GameEventBus.ActionPerformed
                var busComp = Bridge.FindComponent(game, "MelvorBase:EventBus", "Bus");
                var eventBus = Bridge.Prop(busComp, "EventBus");
                var actionPerf = Bridge.Prop(eventBus, "ActionPerformed");
                if (actionPerf != null)
                {
                    var sub = actionPerf.GetType().GetMethod("Subscribe");
                    if (sub != null)
                    {
                        var handlerType = sub.GetParameters()[0].ParameterType;
                        var mi = typeof(PlanScheduler).GetMethod(nameof(OnActionPerformed), BindingFlags.Static | BindingFlags.NonPublic);
                        var del = Delegate.CreateDelegate(handlerType, mi);
                        sub.Invoke(actionPerf, new object[] { del });
                        Bridge.Log("PlanScheduler subscribed to EventBus.ActionPerformed");
                    }
                }

                // 2. Combat.Enemy.Killed
                var enemyComp = Bridge.FindComponent(game, "MelvorBase:Combat", "Enemy");
                var killedEv = enemyComp?.GetType().GetEvent("Killed");
                if (killedEv != null)
                {
                    var mi = typeof(PlanScheduler).GetMethod(nameof(OnEnemyKilled), BindingFlags.Static | BindingFlags.NonPublic);
                    var del = Delegate.CreateDelegate(killedEv.EventHandlerType, mi);
                    killedEv.AddEventHandler(enemyComp, del);
                    Bridge.Log("PlanScheduler subscribed to Enemy.Killed");
                }

                // 3. Combat.Areas.DungeonCompleted
                var areasComp = Bridge.FindComponent(game, "MelvorBase:Combat", "Areas");
                var dungEv = areasComp?.GetType().GetEvent("DungeonCompleted");
                if (dungEv != null)
                {
                    var mi = typeof(PlanScheduler).GetMethod(nameof(OnDungeonCompleted), BindingFlags.Static | BindingFlags.NonPublic);
                    var del = Delegate.CreateDelegate(dungEv.EventHandlerType, mi);
                    dungEv.AddEventHandler(areasComp, del);
                    Bridge.Log("PlanScheduler subscribed to CombatAreas.DungeonCompleted");
                }

                // 4. Combat.Player.GlobalHealth.SelfCurrentChanged (instant proactive auto-eat for Agility/Thieving/Combat!)
                var playerComp = Bridge.FindComponent(game, "MelvorBase:Combat", "Player");
                var gHealth = Bridge.Prop(playerComp, "GlobalHealth");
                var hpEv = gHealth?.GetType().GetEvent("SelfCurrentChanged");
                if (hpEv != null)
                {
                    var mi = typeof(PlanScheduler).GetMethod(nameof(OnPlayerHealthChanged), BindingFlags.Static | BindingFlags.NonPublic);
                    var del = Delegate.CreateDelegate(hpEv.EventHandlerType, mi);
                    hpEv.AddEventHandler(gHealth, del);
                    Bridge.Log("PlanScheduler subscribed to GlobalHealth.SelfCurrentChanged (proactive auto-eat ready)");
                }
            }
            catch (Exception e)
            {
                Bridge.Log("PlanScheduler HookGameEvents warning: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void OnPlayerHealthChanged(object sender, EventArgs e)
        {
            // Fast exit & re-entrancy guard (ManualEat itself fires SelfCurrentChanged with NewValue > OldValue)
            if (Interlocked.CompareExchange(ref _inHealthHandler, 1, 0) != 0) return;
            try
            {
                bool enabled;
                int targetHp, abortHp, minFoodQty;
                bool stopOnLow;
                lock (LockObj)
                {
                    if (_state.Status != "running" || !_stepDispatched || !_proactiveEatEnabled) return;
                    enabled = _proactiveEatEnabled;
                    targetHp = _proactiveTargetHp;
                    abortHp = _proactiveAbortHp;
                    minFoodQty = _proactiveMinFoodQty;
                    stopOnLow = _proactiveStopOnLowFood;
                }
                if (!enabled) return;

                int oldVal = Convert.ToInt32(Bridge.Prop(e, "OldValue") ?? 0);
                int newVal = Convert.ToInt32(Bridge.Prop(e, "NewValue") ?? 0);
                // Only react to damage (HP drop) while still alive
                if (newVal >= oldVal || newVal <= 0) return;
                if (newVal >= targetHp && (abortHp <= 0 || newVal >= abortHp)) return;

                var game = Bridge.GetGame();
                if (game == null) return;

                // We are already on the main game thread inside Health.Damage -> SelfCurrentChanged!
                if (!ExecuteProactiveEatOnMain(game, targetHp, abortHp, minFoodQty, stopOnLow, out string failReason))
                {
                    Bridge.Log($"PROACTIVE SAFETY STOP (event): {failReason}");
                    lock (LockObj)
                    {
                        if (_state.Status == "running")
                        {
                            RecordHistoryLocked("safety_stopped", failReason);
                            _state.Status = "paused";
                            _state.StatusReason = "safety:" + failReason;
                            _stepDispatched = false;
                            _proactiveEatEnabled = false;
                            PersistStateLocked();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Bridge.Log("OnPlayerHealthChanged warning: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _inHealthHandler, 0);
            }
        }

        private static void OnActionPerformed(object sender, EventArgs e)
        {
            bool isSub = Bridge.Prop(e, "IsSubAction") is bool b && b;
            lock (LockObj)
            {
                if (_state.Status != "running" || !_stepDispatched) return;
                if (isSub) _stepSubActionCount++;
                else _stepActionCount++;
            }
        }

        private static void OnEnemyKilled(object sender, EventArgs e)
        {
            lock (LockObj)
            {
                if (_state.Status != "running" || !_stepDispatched) return;
                _stepKillCount++;
            }
        }

        private static void OnDungeonCompleted(object sender, EventArgs e)
        {
            lock (LockObj)
            {
                if (_state.Status != "running" || !_stepDispatched) return;
                _stepDungeonCount++;
            }
        }

        // ------------------------------------------------------------------
        // HTTP handlers
        // ------------------------------------------------------------------

        public static string HandleSetPlan(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return Bridge.Serialize(new { ok = false, error = "empty plan body" });

            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var incoming = JsonSerializer.Deserialize<PlanDefinition>(body, opts);
            if (incoming == null || incoming.Steps == null || incoming.Steps.Count == 0)
                return Bridge.Serialize(new { ok = false, error = "plan must contain at least one step" });

            lock (LockObj)
            {
                _state = new PlanState
                {
                    Plan = incoming,
                    Status = incoming.AutoStart ? "running" : "paused",
                    CurrentIndex = 0,
                    CreatedAtUtc = DateTime.UtcNow.ToString("o"),
                    UpdatedAtUtc = DateTime.UtcNow.ToString("o"),
                    StatusReason = incoming.AutoStart ? "started" : "loaded_paused",
                    History = new List<StepHistoryEntry>()
                };
                ResetStepRuntime();
                PersistStateLocked();
            }

            Bridge.Log($"Plan loaded: '{incoming.Name}' ({incoming.Steps.Count} steps, status={_state.Status})");
            return HandleStatus();
        }

        public static string HandleStatus()
        {
            lock (LockObj)
            {
                SyncLiveProgressLocked();
                return JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = false });
            }
        }

        public static Dictionary<string, object> GetShortStatus()
        {
            lock (LockObj)
            {
                SyncLiveProgressLocked();
                return new Dictionary<string, object>
                {
                    ["name"] = _state.Plan?.Name,
                    ["status"] = _state.Status,
                    ["reason"] = _state.StatusReason,
                    ["current_index"] = _state.CurrentIndex,
                    ["total_steps"] = _state.Plan?.Steps?.Count ?? 0,
                    ["current_step_label"] = GetCurrentStepLabelLocked(),
                    ["step_elapsed_seconds"] = _state.CurrentStepProgress?.ElapsedSeconds ?? 0,
                    ["step_actions"] = _state.CurrentStepProgress?.ActionCount ?? 0,
                    ["step_kills"] = _state.CurrentStepProgress?.KillCount ?? 0
                };
            }
        }

        public static string HandlePause()
        {
            lock (LockObj)
            {
                if (_state.Status == "running")
                {
                    _state.Status = "paused";
                    _state.StatusReason = "paused_by_user";
                    _state.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
                    PersistStateLocked();
                }
            }
            return HandleStatus();
        }

        public static string HandleResume()
        {
            lock (LockObj)
            {
                if (_state.Plan != null && _state.CurrentIndex < _state.Plan.Steps.Count
                    && (_state.Status == "paused" || _state.Status == "pending_start"))
                {
                    _state.Status = "running";
                    _state.StatusReason = "resumed";
                    _state.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
                    // Re-sync expected entity if step was already dispatched, or re-dispatch cleanly
                    _stepDispatched = false;
                    PersistStateLocked();
                }
            }
            return HandleStatus();
        }

        /// <summary>
        /// Remove a not-yet-started step from the active plan. body: {"index": N} (0-based).
        /// Steps that already ran cannot be removed; removing the running step stops its action and moves on.
        /// </summary>
        public static string HandleRemoveStep(string body)
        {
            int index = -1;
            try
            {
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var iv)) index = iv;
                }
            }
            catch { }
            lock (LockObj)
            {
                string Fail(string why) => JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = false, ["error"] = why });
                var st = _state.Status;
                if (_state.Plan?.Steps == null || (st != "running" && st != "paused" && st != "pending_start"))
                    return Fail("no active plan");
                if (index < 0 || index >= _state.Plan.Steps.Count) return Fail("step index out of range");
                if (index < _state.CurrentIndex) return Fail("steps that already ran cannot be removed");
                var removed = _state.Plan.Steps[index];
                if (index == _state.CurrentIndex && st != "pending_start")
                {
                    // Removing the step that is running right now: stop its game action, drop the step,
                    // and let the scheduler start whatever slid into this position (or finish the plan).
                    try
                    {
                        using var empty = JsonDocument.Parse("{}");
                        GameOperations.ExecuteOp("stop_action", empty.RootElement);
                    }
                    catch (Exception e) { Bridge.Log("HandleRemoveStep: stop_action failed: " + e.Message); }
                    _state.Plan.Steps.RemoveAt(index);
                    ResetStepRuntime();
                    if (_state.CurrentIndex >= _state.Plan.Steps.Count)
                    {
                        _state.Status = "completed";
                        _state.StatusReason = "all_steps_finished";
                    }
                    PersistStateLocked();
                    Bridge.Log("Running plan step removed by user: #" + index + " " + (removed?.Label ?? removed?.Op));
                    return HandleStatus();
                }
                if (index == _state.CurrentIndex && _state.Plan.Steps.Count <= 1) return Fail("cannot remove the only step");
                _state.Plan.Steps.RemoveAt(index);
                PersistStateLocked();
                Bridge.Log("Plan step removed by user: #" + index + " " + (removed?.Label ?? removed?.Op));
            }
            return HandleStatus();
        }

        public static string HandleSkip()
        {
            lock (LockObj)
            {
                if (_state.Plan != null && _state.CurrentIndex < _state.Plan.Steps.Count)
                {
                    RecordHistoryLocked("skipped", "skipped_by_user");
                    _state.CurrentIndex++;
                    ResetStepRuntime();
                    if (_state.CurrentIndex >= _state.Plan.Steps.Count)
                    {
                        _state.Status = "completed";
                        _state.StatusReason = "all_steps_finished";
                        StopGameActionIfConfiguredLocked();
                    }
                    PersistStateLocked();
                }
            }
            return HandleStatus();
        }

        /// <summary>
        /// When the plan was submitted with stop_on_complete, stop the in-game action whenever the
        /// plan ends (completed via skip / instant op, or aborted by a failed step). Caller holds LockObj.
        /// </summary>
        private static void StopGameActionIfConfiguredLocked()
        {
            if (_state.Plan == null || !_state.Plan.StopOnComplete) return;
            try
            {
                using var empty = JsonDocument.Parse("{}");
                GameOperations.ExecuteOp("stop_action", empty.RootElement);
            }
            catch (Exception e) { Bridge.Log("stop_on_complete stop_action failed: " + e.Message); }
        }

        public static string HandleCancel(string body)
        {
            // Default: a plan configured with stop_on_complete also stops the game action when
            // cancelled; an explicit "stop_action": true/false in the request overrides that.
            bool stopGameAction;
            lock (LockObj) { stopGameAction = _state.Plan != null && _state.Plan.StopOnComplete; }
            try
            {
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("stop_action", out var sa))
                    {
                        if (sa.ValueKind == JsonValueKind.True) stopGameAction = true;
                        else if (sa.ValueKind == JsonValueKind.False) stopGameAction = false;
                    }
                }
            }
            catch { }

            lock (LockObj)
            {
                if (_state.Status == "running" || _state.Status == "paused" || _state.Status == "pending_start")
                {
                    _state.Status = "cancelled";
                    _state.StatusReason = "cancelled_by_user";
                    _state.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
                    ResetStepRuntime();
                    PersistStateLocked();
                }
            }

            if (stopGameAction)
            {
                using var empty = JsonDocument.Parse("{}");
                GameOperations.ExecuteOp("stop_action", empty.RootElement);
            }
            return HandleStatus();
        }

        /// <summary>
        /// Forget a finished plan (completed / cancelled / incompatible / error) and delete
        /// melvor2_plan.json. Active plans (running / paused / pending_start) are refused:
        /// cancel them first.
        /// </summary>
        public static string HandleClear()
        {
            lock (LockObj)
            {
                var st = _state.Status;
                if (st == "running" || st == "paused" || st == "pending_start")
                {
                    // Active plan: only wipe the finished-step history, keep the plan running.
                    _state.History = new List<StepHistoryEntry>();
                    PersistStateLocked();
                    Bridge.Log("Plan history cleared by user (plan stays active)");
                    return HandleStatus();
                }
                _state = new PlanState();
                ResetStepRuntime();
                try { if (File.Exists(PlanFilePath)) File.Delete(PlanFilePath); }
                catch (Exception e) { Bridge.Log("HandleClear: could not delete plan file: " + e.Message); }
                _lastSeenPlanFileMtimeUtc = DateTime.MinValue;
                Bridge.Log("Plan cleared by user");
            }
            return HandleStatus();
        }

        public static void ShutdownOnIncompatibility(string reason)
        {
            lock (LockObj)
            {
                if (_state.Status == "running" || _state.Status == "pending_start" || _state.Status == "paused")
                {
                    _state.Status = "incompatible";
                    _state.StatusReason = reason;
                    _state.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
                    ResetStepRuntime();
                    PersistStateLocked();
                }
            }
            Bridge.Log("PlanScheduler gracefully shut down due to EA incompatibility.");
        }

        // ------------------------------------------------------------------
        // Background 1-second execution loop
        // ------------------------------------------------------------------

        private static void TickLoop()
        {
            while (!CompatibilityGuard.IsDisabled)
            {
                try
                {
                    Thread.Sleep(1000);
                    if (CompatibilityGuard.IsDisabled) break;
                    TickOnce();
                    CompatibilityGuard.ResetCircuitBreaker();
                }
                catch (Exception e)
                {
                    CompatibilityGuard.RecordRuntimeError("PlanScheduler.TickOnce", e);
                }
            }
            Bridge.Log("PlanScheduler background loop exited cleanly.");
        }

        private static void TickOnce()
        {
            // Periodically check if an external tool (e.g. MCP while game was starting) updated melvor2_plan.json
            if ((DateTime.UtcNow - _lastDiskCheckUtc).TotalSeconds >= 5)
            {
                _lastDiskCheckUtc = DateTime.UtcNow;
                CheckExternalPlanFile();
            }

            var game = Bridge.GetGame();
            if (game == null) return; // Wait until player enters a save

            // Wait until save is fully loaded
            if (Bridge.Prop(game, "IsSaveLoaded") is bool loaded && !loaded) return;

            PlanStep stepToDispatch = null;
            PlanStep runningStep = null;
            PlanDefinition planRef = null;

            lock (LockObj)
            {
                if (_state.Status == "pending_start" && _state.Plan != null && _state.Plan.Steps.Count > 0)
                {
                    _state.Status = "running";
                    _state.StatusReason = "auto_started_on_game_load";
                    _state.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
                    PersistStateLocked();
                }

                if (_state.Status != "running" || _state.Plan == null) return;
                planRef = _state.Plan;

                if (_state.CurrentIndex >= planRef.Steps.Count)
                {
                    _state.Status = "completed";
                    _state.StatusReason = "all_steps_finished";
                    _state.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
                    PersistStateLocked();
                    if (planRef.StopOnComplete)
                    {
                        using var empty = JsonDocument.Parse("{}");
                        GameOperations.ExecuteOp("stop_action", empty.RootElement);
                    }
                    return;
                }

                if (!_stepDispatched)
                    stepToDispatch = planRef.Steps[_state.CurrentIndex];
                else
                    runningStep = planRef.Steps[_state.CurrentIndex];
            }

            if (stepToDispatch != null)
            {
                DispatchStep(game, stepToDispatch);
                return;
            }

            if (runningStep != null)
            {
                EvaluateRunningStep(game, planRef, runningStep);
            }
        }

        private static void DispatchStep(object game, PlanStep step)
        {
            Bridge.Log($"PlanScheduler dispatching step [{_state.CurrentIndex}] {step.Label ?? step.Op} (op={step.Op})");

            // Snapshot item quantities for item_gained conditions
            var snapshots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (step.Until?.ItemGained != null && !string.IsNullOrWhiteSpace(step.Until.ItemGained.Item))
            {
                snapshots[step.Until.ItemGained.Item] = Bridge.GetBankItemQuantity(game, step.Until.ItemGained.Item);
            }

            JsonElement paramEl;
            using var doc = step.Params.HasValue
                ? JsonDocument.Parse(step.Params.Value.GetRawText())
                : JsonDocument.Parse("{}");
            paramEl = doc.RootElement;

            // Pre-flight Agility / Combat / Thieving HP & Proactive Auto-Eat safety check
            var preFlight = RunPreFlightSafety(game, step, paramEl, out bool proactiveOn, out int targetHp, out int abortHp, out int courseMaxHit);
            if (!preFlight.ok)
            {
                Bridge.Log($"Step [{_state.CurrentIndex}] blocked by pre-flight safety: {preFlight.error}");
                lock (LockObj)
                {
                    string onErr = (step.OnError ?? "abort").ToLowerInvariant();
                    RecordHistoryLocked("safety_blocked", preFlight.error);
                    if (onErr == "skip")
                    {
                        _state.CurrentIndex++;
                        ResetStepRuntime();
                    }
                    else
                    {
                        _state.Status = "paused";
                        _state.StatusReason = "safety:" + preFlight.error;
                        ResetStepRuntime();
                    }
                    PersistStateLocked();
                }
                return;
            }

            // Arm proactive auto-eat BEFORE launching the action so even the very first hit is protected
            lock (LockObj)
            {
                _proactiveEatEnabled = proactiveOn;
                _proactiveTargetHp = targetHp;
                _proactiveAbortHp = abortHp;
                _proactiveMinFoodQty = step.Safety?.MinFoodQty ?? 0;
                _proactiveStopOnLowFood = step.Safety?.StopOnLowFood ?? true;
                _proactiveEatCount = 0;
                _activeCourseMaxHit = courseMaxHit;
            }

            var res = GameOperations.ExecuteOp(step.Op, paramEl);
            bool ok = res.TryGetValue("ok", out var okObj) && okObj is bool b && b;
            string err = res.TryGetValue("error", out var errObj) ? errObj?.ToString() : null;

            bool isContinuous = GameOperations.ContinuousOps.Contains(step.Op) && step.Until != null && step.Until.HasAnyCondition();

            lock (LockObj)
            {
                _stepStartedUtc = DateTime.UtcNow;
                _stepActionCount = 0;
                _stepSubActionCount = 0;
                _stepKillCount = 0;
                _stepDungeonCount = 0;
                _stepStartItems = snapshots;
                _retryCount = 0;

                if (!ok)
                {
                    _proactiveEatEnabled = false;
                    string onErr = (step.OnError ?? "abort").ToLowerInvariant();
                    RecordHistoryLocked("failed", err ?? "operation returned ok=false");
                    if (onErr == "skip")
                    {
                        Bridge.Log($"Step [{_state.CurrentIndex}] failed ({err}), skipping as configured");
                        _state.CurrentIndex++;
                        ResetStepRuntime();
                    }
                    else
                    {
                        Bridge.Log($"Step [{_state.CurrentIndex}] failed ({err}), aborting plan");
                        _state.Status = "failed";
                        _state.StatusReason = $"step {_state.CurrentIndex} failed: {err ?? "ok=false"}";
                        StopGameActionIfConfiguredLocked();
                    }
                    PersistStateLocked();
                    return;
                }

                if (!isContinuous)
                {
                    // Instant one-shot operation — done immediately!
                    RecordHistoryLocked("done", "instant_op_succeeded");
                    _state.CurrentIndex++;
                    ResetStepRuntime();
                    if (_state.CurrentIndex >= _state.Plan.Steps.Count)
                    {
                        _state.Status = "completed";
                        _state.StatusReason = "all_steps_finished";
                        StopGameActionIfConfiguredLocked();
                    }
                    PersistStateLocked();
                    return;
                }

                // Continuous step started! Record expected active entity/action for manual override detection
                _stepDispatched = true;
                CaptureExpectedAction(game, step, paramEl);
                SyncLiveProgressLocked();
                PersistStateLocked();
            }
        }

        private static void CaptureExpectedAction(object game, PlanStep step, JsonElement p)
        {
            _expectedEntity = null;
            _expectedActionId = null;
            if (step.Op.Equals("wait", StringComparison.OrdinalIgnoreCase)) return;

            if (step.Op.Equals("combat_fight", StringComparison.OrdinalIgnoreCase)
                || step.Op.Equals("combat_dungeon", StringComparison.OrdinalIgnoreCase))
            {
                _expectedEntity = "MelvorBase:Combat";
                return;
            }

            if (p.TryGetProperty("entity", out var pe) && pe.ValueKind == JsonValueKind.String)
                _expectedEntity = Bridge.NormalizeId(pe.GetString());
            if (p.TryGetProperty("recipe", out var pr) && pr.ValueKind == JsonValueKind.String)
                _expectedActionId = Bridge.NormalizeId(pr.GetString());
        }

        private static void EvaluateRunningStep(object game, PlanDefinition plan, PlanStep step)
        {
            // 1. Check safety guards (low food + proactive auto-eat belt-and-suspenders tick check)
            if (step.Safety != null && step.Safety.MinFoodQty.HasValue && step.Safety.MinFoodQty.Value > 0)
            {
                int foodQty = GetSelectedFoodQuantity(game);
                if (foodQty < step.Safety.MinFoodQty.Value)
                {
                    Bridge.Log($"SAFETY STOP: food qty {foodQty} < min {step.Safety.MinFoodQty.Value}");
                    if (step.Safety.StopOnLowFood)
                    {
                        using var empty = JsonDocument.Parse("{}");
                        GameOperations.ExecuteOp("stop_action", empty.RootElement);
                    }
                    lock (LockObj)
                    {
                        RecordHistoryLocked("safety_stopped", $"low_food ({foodQty} < {step.Safety.MinFoodQty.Value})");
                        _state.Status = "paused";
                        _state.StatusReason = $"safety:low_food ({foodQty})";
                        _stepDispatched = false;
                        _proactiveEatEnabled = false;
                        PersistStateLocked();
                    }
                    return;
                }
            }

            if (_proactiveEatEnabled)
            {
                int targetHp, abortHp, minFoodQty;
                bool stopOnLow;
                lock (LockObj)
                {
                    targetHp = _proactiveTargetHp;
                    abortHp = _proactiveAbortHp;
                    minFoodQty = _proactiveMinFoodQty;
                    stopOnLow = _proactiveStopOnLowFood;
                }
                string failReason = null;
                bool ok = (bool)Bridge.RunOnMain(() =>
                {
                    var pHealth = GetPlayerHealth(game);
                    int curHp = Convert.ToInt32(Bridge.Prop(pHealth, "Current") ?? 0);
                    if (curHp <= 0 || curHp >= targetHp) return true;
                    return ExecuteProactiveEatOnMain(game, targetHp, abortHp, minFoodQty, stopOnLow, out failReason);
                });
                if (!ok)
                {
                    Bridge.Log($"PROACTIVE SAFETY STOP (tick): {failReason}");
                    lock (LockObj)
                    {
                        RecordHistoryLocked("safety_stopped", failReason ?? "proactive_eat_failed");
                        _state.Status = "paused";
                        _state.StatusReason = "safety:" + (failReason ?? "proactive_eat_failed");
                        _stepDispatched = false;
                        _proactiveEatEnabled = false;
                        PersistStateLocked();
                    }
                    return;
                }
            }

            // 2. Inspect active game action for manual override or unexpected stop
            if (!step.Op.Equals("wait", StringComparison.OrdinalIgnoreCase) && _expectedEntity != null)
            {
                var (isRunning, activeEntity, activeDescId) = GetCurrentActiveAction(game);

                if (isRunning && plan.PauseOnManualOverride)
                {
                    bool entityChanged = !string.Equals(activeEntity, _expectedEntity, StringComparison.OrdinalIgnoreCase);
                    bool recipeChanged = _expectedActionId != null && activeDescId != null
                        && !string.Equals(activeDescId, _expectedActionId, StringComparison.OrdinalIgnoreCase);
                    if (entityChanged || recipeChanged)
                    {
                        Bridge.Log($"Manual override detected (expected {_expectedEntity}/{_expectedActionId}, actual {activeEntity}/{activeDescId}); pausing plan");
                        lock (LockObj)
                        {
                            _state.Status = "paused";
                            _state.StatusReason = $"manual_override ({activeEntity}/{activeDescId})";
                            _stepDispatched = false;
                            PersistStateLocked();
                        }
                        return;
                    }
                }

                if (!isRunning)
                {
                    // Game stopped the action (e.g. out of raw materials, bank full, died)
                    bool exhaustAdvances = step.Until?.UntilExhausted == true
                        || string.Equals(step.OnUnexpectedStop, "advance", StringComparison.OrdinalIgnoreCase);
                    if (exhaustAdvances)
                    {
                        AdvanceStep("action_exhausted");
                        return;
                    }
                    if (string.Equals(step.OnUnexpectedStop, "retry", StringComparison.OrdinalIgnoreCase) && _retryCount < 3)
                    {
                        _retryCount++;
                        Bridge.Log($"Step [{_state.CurrentIndex}] stopped unexpectedly; retry #{_retryCount}");
                        lock (LockObj) { _stepDispatched = false; }
                        return;
                    }
                    lock (LockObj)
                    {
                        RecordHistoryLocked("stopped", "action_stopped_unexpectedly");
                        _state.Status = "paused";
                        _state.StatusReason = "action_stopped_unexpectedly";
                        _stepDispatched = false;
                        PersistStateLocked();
                    }
                    return;
                }
            }

            // 3. Evaluate stop conditions (`until`)
            string metReason = CheckUntilConditions(game, step);
            if (metReason != null)
            {
                AdvanceStep(metReason);
                return;
            }

            // 4. Periodic persistence (every 15s) so offline readers see fresh progress
            if ((DateTime.UtcNow - _lastPersistUtc).TotalSeconds >= 15)
            {
                lock (LockObj)
                {
                    SyncLiveProgressLocked();
                    PersistStateLocked();
                }
            }
        }

        private static string CheckUntilConditions(object game, PlanStep step)
        {
            var u = step.Until;
            if (u == null) return null;

            bool requireAll = string.Equals(step.UntilMode, "all", StringComparison.OrdinalIgnoreCase);
            var checks = new List<(string name, bool met)>();

            double elapsed;
            int actions, subActions, kills, dungeons;
            lock (LockObj)
            {
                elapsed = (DateTime.UtcNow - _stepStartedUtc).TotalSeconds;
                actions = _stepActionCount;
                subActions = _stepSubActionCount;
                kills = _stepKillCount;
                dungeons = _stepDungeonCount;
            }

            if (u.DurationSeconds.HasValue && u.DurationSeconds.Value > 0)
                checks.Add(($"duration>={u.DurationSeconds.Value}s", elapsed >= u.DurationSeconds.Value));

            if (u.ActionCount.HasValue && u.ActionCount.Value > 0)
                checks.Add(($"actions>={u.ActionCount.Value}", actions >= u.ActionCount.Value));

            if (u.SubActionCount.HasValue && u.SubActionCount.Value > 0)
                checks.Add(($"sub_actions>={u.SubActionCount.Value}", subActions >= u.SubActionCount.Value));

            if (u.KillCount.HasValue && u.KillCount.Value > 0)
                checks.Add(($"kills>={u.KillCount.Value}", kills >= u.KillCount.Value));

            if (u.DungeonCount.HasValue && u.DungeonCount.Value > 0)
                checks.Add(($"dungeons>={u.DungeonCount.Value}", dungeons >= u.DungeonCount.Value));

            if (u.ItemQty != null && !string.IsNullOrWhiteSpace(u.ItemQty.Item))
            {
                int cur = Bridge.GetBankItemQuantity(game, u.ItemQty.Item);
                if (u.ItemQty.Gte.HasValue)
                    checks.Add(($"item_qty({u.ItemQty.Item})>={u.ItemQty.Gte.Value}", cur >= u.ItemQty.Gte.Value));
                if (u.ItemQty.Lte.HasValue)
                    checks.Add(($"item_qty({u.ItemQty.Item})<={u.ItemQty.Lte.Value}", cur <= u.ItemQty.Lte.Value));
            }

            if (u.ItemGained != null && !string.IsNullOrWhiteSpace(u.ItemGained.Item) && u.ItemGained.Amount > 0)
            {
                int start = _stepStartItems.TryGetValue(u.ItemGained.Item, out var sq) ? sq : 0;
                int cur = Bridge.GetBankItemQuantity(game, u.ItemGained.Item);
                checks.Add(($"item_gained({u.ItemGained.Item})>={u.ItemGained.Amount}", (cur - start) >= u.ItemGained.Amount));
            }

            if (u.SkillLevel != null && !string.IsNullOrWhiteSpace(u.SkillLevel.Skill) && u.SkillLevel.Gte > 0)
            {
                int lvl = Bridge.GetSkillLevel(game, u.SkillLevel.Skill);
                checks.Add(($"skill_level({u.SkillLevel.Skill})>={u.SkillLevel.Gte}", lvl >= u.SkillLevel.Gte));
            }

            if (u.AnimalLevel != null && !string.IsNullOrWhiteSpace(u.AnimalLevel.Animal) && u.AnimalLevel.Gte > 0)
            {
                int alvl = Bridge.GetHuntingAnimalLevel(game, u.AnimalLevel.Animal);
                checks.Add(($"animal_level({u.AnimalLevel.Animal})>={u.AnimalLevel.Gte}", alvl >= u.AnimalLevel.Gte));
            }

            if (u.QuestStepDone != null && !string.IsNullOrWhiteSpace(u.QuestStepDone.Quest))
            {
                bool qMet = CheckQuestDone(game, u.QuestStepDone.Quest, u.QuestStepDone.Step);
                checks.Add(($"quest_done({u.QuestStepDone.Quest})", qMet));
            }

            if (checks.Count == 0) return null;

            if (requireAll)
            {
                foreach (var c in checks) if (!c.met) return null;
                return "all_met:" + string.Join("+", checks.ConvertAll(c => c.name));
            }
            else
            {
                foreach (var c in checks) if (c.met) return c.name;
                return null;
            }
        }

        private static bool CheckQuestDone(object game, string questId, string stepId)
        {
            var qComp = Bridge.FindComponent(game, "MelvorBase:Quests", "Quests");
            if (qComp == null) return false;
            var nid = Bridge.NormalizeId(questId);
            foreach (var aq in Bridge.EnumerateDictionaryValues(Bridge.Prop(qComp, "ActiveQuests")))
            {
                var id = Bridge.Prop(Bridge.Prop(aq, "Data"), "Id")?.ToString();
                if (!string.Equals(id, nid, StringComparison.OrdinalIgnoreCase)) continue;
                var qState = Bridge.Prop(aq, "State")?.ToString();
                if (qState == "Completed" || qState == "Claimed") return true;
                if (stepId != null)
                {
                    var steps = Bridge.Prop(aq, "ActiveSteps") as IEnumerable;
                    if (steps != null)
                    {
                        foreach (var s in steps)
                        {
                            if (Bridge.Prop(s, "Id")?.ToString() == stepId)
                                return Bridge.Prop(s, "State")?.ToString() == "Complete";
                        }
                    }
                }
                return false;
            }
            return false;
        }

        private static (bool isRunning, string entityId, string descId) GetCurrentActiveAction(object game)
        {
            var am = Bridge.Prop(game, "ActionManager");
            var active = Bridge.Prop(am, "ActiveActions") as IEnumerable;
            if (active != null)
            {
                foreach (var a in active)
                {
                    if (Bridge.Prop(a, "IsStarted") is bool st && st)
                    {
                        var eid = Bridge.Prop(Bridge.Prop(a, "Entity"), "Id")?.ToString();
                        var did = Bridge.Prop(Bridge.Prop(a, "CurrentDescription"), "Id")?.ToString();
                        return (true, eid, did);
                    }
                }
            }
            return (false, null, null);
        }

        private static void AdvanceStep(string reason)
        {
            Bridge.Log($"PlanScheduler step [{_state.CurrentIndex}] completed ({reason})");
            lock (LockObj)
            {
                RecordHistoryLocked("done", reason);
                _state.CurrentIndex++;
                ResetStepRuntime();
                if (_state.Plan != null && _state.CurrentIndex >= _state.Plan.Steps.Count)
                {
                    _state.Status = "completed";
                    _state.StatusReason = "all_steps_finished";
                    if (_state.Plan.StopOnComplete)
                    {
                        using var empty = JsonDocument.Parse("{}");
                        GameOperations.ExecuteOp("stop_action", empty.RootElement);
                    }
                }
                PersistStateLocked();
            }
        }

        // ------------------------------------------------------------------
        // Proactive Auto-Eat & Agility / Combat / Thieving HP Safety Helpers
        // ------------------------------------------------------------------

        private static object GetPlayerHealth(object game)
        {
            var player = Bridge.FindComponent(game, "MelvorBase:Combat", "Player");
            return Bridge.Prop(player, "GlobalHealth");
        }

        private static int GetSelectedFoodQuantity(object game)
        {
            var foodComp = Bridge.FindComponent(game, "MelvorBase:Combat", "Food");
            var selFood = Bridge.Prop(foodComp, "SelectedFood");
            if (selFood == null) return 0;
            var fid = Bridge.Prop(Bridge.Prop(selFood, "Item"), "Id")?.ToString();
            return fid != null ? Bridge.GetBankItemQuantity(game, fid) : 0;
        }

        private static int GetAgilityCourseMaxHit(object game, string courseId, string pathId)
        {
            var agility = Bridge.FindComponent(game, "MelvorBase:Agility", "Action");
            if (agility == null || string.IsNullOrWhiteSpace(courseId)) return 0;
            var courseObj = GameOperations.FindOption(agility, Bridge.NormalizeId(courseId));
            if (courseObj == null) return 0;

            object targetPath = null;
            if (!string.IsNullOrWhiteSpace(pathId))
            {
                var normPath = Bridge.NormalizeId(pathId);
                foreach (var p in Bridge.EnumerateDictionaryValues(Bridge.Prop(courseObj, "ActivePaths")))
                {
                    var pid = Bridge.Prop(Bridge.Prop(p, "Path"), "Id")?.ToString();
                    if (string.Equals(pid, normPath, StringComparison.OrdinalIgnoreCase))
                    {
                        targetPath = p;
                        break;
                    }
                }
            }
            if (targetPath == null)
            {
                targetPath = Bridge.Prop(courseObj, "SelectedPath");
            }

            var pathsToCheck = new List<object>();
            if (targetPath != null) pathsToCheck.Add(targetPath);
            else
            {
                foreach (var p in Bridge.EnumerateDictionaryValues(Bridge.Prop(courseObj, "ActivePaths")))
                    pathsToCheck.Add(p);
            }

            int maxDmg = 0;
            foreach (var p in pathsToCheck)
            {
                var obsList = (Bridge.Field(p, "_obstacles") ?? Bridge.Prop(p, "Obstacles")) as IEnumerable;
                if (obsList == null)
                    obsList = Bridge.EnumerateDictionaryValues(Bridge.Field(p, "_obstacleLookup"));
                foreach (var obs in obsList)
                {
                    // Shortcutted obstacles cannot fail and deal 0 damage
                    if (Bridge.Prop(obs, "ShortcutCreated") is bool sc && sc) continue;
                    int dmg = 0;
                    var stats = Bridge.Prop(obs, "Stats");
                    var dmgStat = Bridge.Prop(stats, "Damage");
                    var statVal = Bridge.Prop(dmgStat, "Value");
                    if (statVal != null) dmg = (int)Math.Ceiling(Convert.ToDouble(statVal));
                    else
                    {
                        var rawDmg = Bridge.Prop(Bridge.Prop(obs, "Obstacle"), "Damage");
                        if (rawDmg != null) dmg = Convert.ToInt32(rawDmg);
                    }
                    if (dmg > maxDmg) maxDmg = dmg;
                }
            }
            return maxDmg;
        }

        private static (bool ok, string error) RunPreFlightSafety(
            object game,
            PlanStep step,
            JsonElement paramEl,
            out bool proactiveOn,
            out int targetHp,
            out int abortHp,
            out int courseMaxHit)
        {
            proactiveOn = false;
            targetHp = 0;
            abortHp = 0;
            courseMaxHit = 0;

            bool isAgility = step.Op.Equals("start_action", StringComparison.OrdinalIgnoreCase)
                && paramEl.ValueKind == JsonValueKind.Object
                && paramEl.TryGetProperty("entity", out var pe)
                && string.Equals(Bridge.NormalizeId(pe.GetString()), "MelvorBase:Agility", StringComparison.OrdinalIgnoreCase);

            var safety = step.Safety;
            bool hasProactiveConfig = safety != null && (
                safety.ProactiveEat
                || (safety.EatBelowHp.HasValue && safety.EatBelowHp.Value > 0)
                || (safety.EatBelowHpPercent.HasValue && safety.EatBelowHpPercent.Value > 0));

            if (!isAgility && !hasProactiveConfig) return (true, null);

            var pHealth = GetPlayerHealth(game);
            int maxHp = Convert.ToInt32(Bridge.Prop(pHealth, "Max") ?? 0);
            if (maxHp <= 0) return (true, null);

            double aeThreshold = 0.25;
            var foodComp = Bridge.FindComponent(game, "MelvorBase:Combat", "Food");
            var foodStats = Bridge.Prop(foodComp, "Stats");
            if (foodStats != null && Bridge.Prop(Bridge.Prop(foodStats, "AutoEatThreshold"), "Value") is double t)
                aeThreshold = t;
            int builtinAeHp = (int)Math.Round(aeThreshold * maxHp);

            if (isAgility)
            {
                string courseId = paramEl.TryGetProperty("recipe", out var pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null;
                string pathId = paramEl.TryGetProperty("path", out var pp) && pp.ValueKind == JsonValueKind.String ? pp.GetString() : null;
                courseMaxHit = GetAgilityCourseMaxHit(game, courseId, pathId);

                bool allowLethal = safety != null && safety.AllowLethal;
                if (courseMaxHit >= maxHp && !allowLethal)
                {
                    return (false, $"lethal_agility_course (max_hit={courseMaxHit} >= max_hp={maxHp})");
                }
                if (courseMaxHit >= builtinAeHp && !hasProactiveConfig && !allowLethal)
                {
                    return (false, $"unsafe_agility_course (max_hit={courseMaxHit} >= auto_eat_hp={builtinAeHp}); choose safer course or enable safety.proactive_eat=true");
                }
            }

            if (hasProactiveConfig)
            {
                int buffer = safety.EatBuffer > 0 ? safety.EatBuffer : 15;
                int desired = 0;
                if (safety.EatBelowHp.HasValue && safety.EatBelowHp.Value > 0)
                    desired = Math.Max(desired, safety.EatBelowHp.Value);
                if (safety.EatBelowHpPercent.HasValue && safety.EatBelowHpPercent.Value > 0)
                    desired = Math.Max(desired, (int)Math.Ceiling(safety.EatBelowHpPercent.Value * maxHp));
                if (courseMaxHit > 0)
                    desired = Math.Max(desired, courseMaxHit + buffer);
                if (desired <= 0)
                    desired = (int)Math.Ceiling(0.60 * maxHp); // sensible default if proactive_eat=true with no explicit threshold

                targetHp = Math.Min(maxHp, desired);
                abortHp = safety.AbortBelowHp ?? (courseMaxHit > 0 ? Math.Min(maxHp - 1, courseMaxHit + 1) : 0);
                proactiveOn = true;

                int capTarget = targetHp;
                int capAbort = abortHp;
                int minFood = safety.MinFoodQty ?? 1;
                string failReason = null;
                bool healed = (bool)Bridge.RunOnMain(() =>
                    ExecuteProactiveEatOnMain(game, capTarget, capAbort, minFood, stopOnFail: false, out failReason));
                if (!healed)
                {
                    return (false, failReason ?? $"pre_heal_failed (target_hp={targetHp})");
                }
                Bridge.Log($"Proactive Auto-Eat armed: target_hp={targetHp}/{maxHp}, abort_hp={abortHp}, course_max_hit={courseMaxHit}, min_food={minFood}");
            }

            return (true, null);
        }

        /// <summary>
        /// Must be called on the main game thread (either directly inside
        /// GlobalHealth.SelfCurrentChanged or via Bridge.RunOnMain).
        /// </summary>
        private static bool ExecuteProactiveEatOnMain(
            object game,
            int targetHp,
            int abortHp,
            int minFoodQty,
            bool stopOnFail,
            out string failReason)
        {
            failReason = null;
            var pHealth = GetPlayerHealth(game);
            var foodComp = Bridge.FindComponent(game, "MelvorBase:Combat", "Food");
            if (pHealth == null || foodComp == null) return true;

            int curHp = Convert.ToInt32(Bridge.Prop(pHealth, "Current") ?? 0);
            int maxHp = Convert.ToInt32(Bridge.Prop(pHealth, "Max") ?? 0);
            int effectiveTarget = Math.Min(maxHp, targetHp);
            if (curHp >= effectiveTarget) return true;

            int foodQty = GetSelectedFoodQuantity(game);
            if (minFoodQty > 0 && foodQty < minFoodQty)
            {
                failReason = $"low_food ({foodQty} < {minFoodQty})";
                if (stopOnFail) StopActiveActionOnMain(game);
                return false;
            }
            if (foodQty <= 0)
            {
                failReason = "no_selected_food";
                if (stopOnFail) StopActiveActionOnMain(game);
                return false;
            }

            var manualEat = foodComp.GetType().GetMethod("ManualEat", Type.EmptyTypes);
            if (manualEat == null)
            {
                failReason = "ManualEat_missing";
                if (stopOnFail) StopActiveActionOnMain(game);
                return false;
            }

            int eats = 0;
            while (curHp < effectiveTarget && eats < 20)
            {
                int prevHp = curHp;
                manualEat.Invoke(foodComp, null);
                curHp = Convert.ToInt32(Bridge.Prop(pHealth, "Current") ?? 0);
                if (curHp <= prevHp) break;
                eats++;
                Interlocked.Increment(ref _proactiveEatCount);
            }

            int postFoodQty = GetSelectedFoodQuantity(game);
            if (minFoodQty > 0 && postFoodQty < minFoodQty)
            {
                failReason = $"low_food_after_eat ({postFoodQty} < {minFoodQty})";
                if (stopOnFail) StopActiveActionOnMain(game);
                return false;
            }
            if (curHp < effectiveTarget && (abortHp <= 0 || curHp < abortHp))
            {
                failReason = $"proactive_eat_insufficient (hp={curHp} < target={effectiveTarget})";
                if (stopOnFail) StopActiveActionOnMain(game);
                return false;
            }
            return true;
        }

        private static void StopActiveActionOnMain(object game)
        {
            try
            {
                var am = Bridge.Prop(game, "ActionManager");
                am?.GetType().GetMethod("TryStopActive", Type.EmptyTypes)?.Invoke(am, null);
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // State & Disk Persistence helpers
        // ------------------------------------------------------------------

        private static void ResetStepRuntime()
        {
            _stepDispatched = false;
            _stepActionCount = 0;
            _stepSubActionCount = 0;
            _stepKillCount = 0;
            _stepDungeonCount = 0;
            _stepStartItems.Clear();
            _expectedEntity = null;
            _expectedActionId = null;
            _retryCount = 0;
            _proactiveEatEnabled = false;
            _proactiveTargetHp = 0;
            _proactiveAbortHp = 0;
            _proactiveMinFoodQty = 0;
            _proactiveStopOnLowFood = true;
            _proactiveEatCount = 0;
            _activeCourseMaxHit = 0;
            _state.CurrentStepProgress = null;
        }

        private static string GetCurrentStepLabelLocked()
        {
            if (_state.Plan?.Steps == null || _state.CurrentIndex < 0 || _state.CurrentIndex >= _state.Plan.Steps.Count)
                return null;
            var s = _state.Plan.Steps[_state.CurrentIndex];
            return s.Label ?? s.Op;
        }

        private static void SyncLiveProgressLocked()
        {
            if (_state.Status == "running" && _stepDispatched)
            {
                _state.CurrentStepProgress = new StepProgress
                {
                    StepIndex = _state.CurrentIndex,
                    Label = GetCurrentStepLabelLocked(),
                    StartedAtUtc = _stepStartedUtc.ToString("o"),
                    ElapsedSeconds = Math.Round((DateTime.UtcNow - _stepStartedUtc).TotalSeconds, 1),
                    ActionCount = _stepActionCount,
                    SubActionCount = _stepSubActionCount,
                    KillCount = _stepKillCount,
                    DungeonCount = _stepDungeonCount,
                    ProactiveEatCount = _proactiveEatCount,
                    ProactiveTargetHp = _proactiveEatEnabled ? _proactiveTargetHp : (int?)null,
                    CourseMaxHit = _activeCourseMaxHit > 0 ? _activeCourseMaxHit : (int?)null
                };
            }
            _state.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
        }

        private static void RecordHistoryLocked(string outcome, string reason)
        {
            var step = (_state.Plan?.Steps != null && _state.CurrentIndex < _state.Plan.Steps.Count)
                ? _state.Plan.Steps[_state.CurrentIndex]
                : null;
            _state.History.Add(new StepHistoryEntry
            {
                StepIndex = _state.CurrentIndex,
                Label = step?.Label ?? step?.Op ?? "?",
                Op = step?.Op,
                Outcome = outcome,
                Reason = reason,
                FinishedAtUtc = DateTime.UtcNow.ToString("o"),
                ElapsedSeconds = _stepDispatched ? Math.Round((DateTime.UtcNow - _stepStartedUtc).TotalSeconds, 1) : 0,
                ActionCount = _stepActionCount,
                KillCount = _stepKillCount,
                DungeonCount = _stepDungeonCount
            });
        }

        private static void PersistStateLocked()
        {
            try
            {
                SyncLiveProgressLocked();
                var json = JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(PlanFilePath, json);
                _lastPersistUtc = DateTime.UtcNow;
                _lastSeenPlanFileMtimeUtc = File.GetLastWriteTimeUtc(PlanFilePath);
            }
            catch (Exception e)
            {
                Bridge.Log("PersistState failed: " + e.Message);
            }
        }

        private static void LoadStateFromDisk()
        {
            try
            {
                if (!File.Exists(PlanFilePath)) return;
                var mtime = File.GetLastWriteTimeUtc(PlanFilePath);
                var json = File.ReadAllText(PlanFilePath);
                var loaded = JsonSerializer.Deserialize<PlanState>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (loaded != null)
                {
                    lock (LockObj)
                    {
                        _state = loaded;
                        _lastSeenPlanFileMtimeUtc = mtime;
                        ResetStepRuntime();
                    }
                    Bridge.Log($"Loaded persisted plan '{loaded.Plan?.Name}' (status={loaded.Status}, step={loaded.CurrentIndex})");
                }
            }
            catch (Exception e)
            {
                Bridge.Log("LoadStateFromDisk warning: " + e.Message);
            }
        }

        private static void CheckExternalPlanFile()
        {
            try
            {
                if (!File.Exists(PlanFilePath)) return;
                var mtime = File.GetLastWriteTimeUtc(PlanFilePath);
                if (mtime <= _lastSeenPlanFileMtimeUtc) return;
                // File was updated externally (e.g. MCP wrote an offline plan while game was closed/loading)
                LoadStateFromDisk();
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // Plan JSON Schema DTOs
    // ------------------------------------------------------------------

    internal sealed class PlanDefinition
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "Unnamed Plan";
        [JsonPropertyName("auto_start")] public bool AutoStart { get; set; } = true;
        [JsonPropertyName("pause_on_manual_override")] public bool PauseOnManualOverride { get; set; } = true;
        [JsonPropertyName("stop_on_complete")] public bool StopOnComplete { get; set; } = false;
        [JsonPropertyName("steps")] public List<PlanStep> Steps { get; set; } = new List<PlanStep>();
    }

    internal sealed class PlanStep
    {
        [JsonPropertyName("label")] public string Label { get; set; }
        [JsonPropertyName("op")] public string Op { get; set; }
        [JsonPropertyName("params")] public JsonElement? Params { get; set; }
        [JsonPropertyName("until")] public StepUntil Until { get; set; }
        [JsonPropertyName("until_mode")] public string UntilMode { get; set; } = "any";
        [JsonPropertyName("on_unexpected_stop")] public string OnUnexpectedStop { get; set; } = "abort";
        [JsonPropertyName("on_error")] public string OnError { get; set; } = "abort";
        [JsonPropertyName("safety")] public StepSafety Safety { get; set; }
    }

    internal sealed class StepUntil
    {
        [JsonPropertyName("duration_seconds")] public double? DurationSeconds { get; set; }
        [JsonPropertyName("action_count")] public int? ActionCount { get; set; }
        [JsonPropertyName("sub_action_count")] public int? SubActionCount { get; set; }
        [JsonPropertyName("kill_count")] public int? KillCount { get; set; }
        [JsonPropertyName("dungeon_count")] public int? DungeonCount { get; set; }
        [JsonPropertyName("item_qty")] public ItemQtyCondition ItemQty { get; set; }
        [JsonPropertyName("item_gained")] public ItemGainedCondition ItemGained { get; set; }
        [JsonPropertyName("skill_level")] public SkillLevelCondition SkillLevel { get; set; }
        [JsonPropertyName("animal_level")] public AnimalLevelCondition AnimalLevel { get; set; }
        [JsonPropertyName("quest_step_done")] public QuestStepCondition QuestStepDone { get; set; }
        [JsonPropertyName("until_exhausted")] public bool UntilExhausted { get; set; }

        public bool HasAnyCondition() =>
            (DurationSeconds.HasValue && DurationSeconds.Value > 0)
            || (ActionCount.HasValue && ActionCount.Value > 0)
            || (SubActionCount.HasValue && SubActionCount.Value > 0)
            || (KillCount.HasValue && KillCount.Value > 0)
            || (DungeonCount.HasValue && DungeonCount.Value > 0)
            || ItemQty != null
            || ItemGained != null
            || SkillLevel != null
            || AnimalLevel != null
            || QuestStepDone != null
            || UntilExhausted;
    }

    internal sealed class ItemQtyCondition
    {
        [JsonPropertyName("item")] public string Item { get; set; }
        [JsonPropertyName("gte")] public int? Gte { get; set; }
        [JsonPropertyName("lte")] public int? Lte { get; set; }
    }

    internal sealed class ItemGainedCondition
    {
        [JsonPropertyName("item")] public string Item { get; set; }
        [JsonPropertyName("amount")] public int Amount { get; set; }
    }

    internal sealed class AnimalLevelCondition
    {
        [JsonPropertyName("animal")] public string Animal { get; set; }
        [JsonPropertyName("gte")] public int Gte { get; set; }
    }

    internal sealed class SkillLevelCondition
    {
        [JsonPropertyName("skill")] public string Skill { get; set; }
        [JsonPropertyName("gte")] public int Gte { get; set; }
    }

    internal sealed class QuestStepCondition
    {
        [JsonPropertyName("quest")] public string Quest { get; set; }
        [JsonPropertyName("step")] public string Step { get; set; }
    }

    internal sealed class StepSafety
    {
        [JsonPropertyName("min_food_qty")] public int? MinFoodQty { get; set; }
        [JsonPropertyName("stop_on_low_food")] public bool StopOnLowFood { get; set; } = true;
        [JsonPropertyName("proactive_eat")] public bool ProactiveEat { get; set; } = false;
        [JsonPropertyName("eat_below_hp")] public int? EatBelowHp { get; set; }
        [JsonPropertyName("eat_below_hp_percent")] public double? EatBelowHpPercent { get; set; }
        [JsonPropertyName("eat_buffer")] public int EatBuffer { get; set; } = 15;
        [JsonPropertyName("abort_below_hp")] public int? AbortBelowHp { get; set; }
        [JsonPropertyName("allow_lethal")] public bool AllowLethal { get; set; } = false;
    }

    internal sealed class StepProgress
    {
        [JsonPropertyName("step_index")] public int StepIndex { get; set; }
        [JsonPropertyName("label")] public string Label { get; set; }
        [JsonPropertyName("started_at_utc")] public string StartedAtUtc { get; set; }
        [JsonPropertyName("elapsed_seconds")] public double ElapsedSeconds { get; set; }
        [JsonPropertyName("action_count")] public int ActionCount { get; set; }
        [JsonPropertyName("sub_action_count")] public int SubActionCount { get; set; }
        [JsonPropertyName("kill_count")] public int KillCount { get; set; }
        [JsonPropertyName("dungeon_count")] public int DungeonCount { get; set; }
        [JsonPropertyName("proactive_eat_count")] public int ProactiveEatCount { get; set; }
        [JsonPropertyName("proactive_target_hp")] public int? ProactiveTargetHp { get; set; }
        [JsonPropertyName("course_max_hit")] public int? CourseMaxHit { get; set; }
    }

    internal sealed class StepHistoryEntry
    {
        [JsonPropertyName("step_index")] public int StepIndex { get; set; }
        [JsonPropertyName("label")] public string Label { get; set; }
        [JsonPropertyName("op")] public string Op { get; set; }
        [JsonPropertyName("outcome")] public string Outcome { get; set; }
        [JsonPropertyName("reason")] public string Reason { get; set; }
        [JsonPropertyName("finished_at_utc")] public string FinishedAtUtc { get; set; }
        [JsonPropertyName("elapsed_seconds")] public double ElapsedSeconds { get; set; }
        [JsonPropertyName("action_count")] public int ActionCount { get; set; }
        [JsonPropertyName("kill_count")] public int KillCount { get; set; }
        [JsonPropertyName("dungeon_count")] public int DungeonCount { get; set; }
    }

    internal sealed class PlanState
    {
        [JsonPropertyName("status")] public string Status { get; set; } = "idle";
        [JsonPropertyName("status_reason")] public string StatusReason { get; set; }
        [JsonPropertyName("current_index")] public int CurrentIndex { get; set; }
        [JsonPropertyName("created_at_utc")] public string CreatedAtUtc { get; set; }
        [JsonPropertyName("updated_at_utc")] public string UpdatedAtUtc { get; set; }
        [JsonPropertyName("current_step_progress")] public StepProgress CurrentStepProgress { get; set; }
        [JsonPropertyName("history")] public List<StepHistoryEntry> History { get; set; } = new List<StepHistoryEntry>();
        [JsonPropertyName("plan")] public PlanDefinition Plan { get; set; }
    }
}
