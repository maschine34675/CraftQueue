using CraftQueue.Server.Models;
using CraftQueue.Server.Stores;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Hideout;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Enums.Hideout;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services.Commerce;
using SPTarkov.Server.Core.Services.Ragfair;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CraftQueue.Server
{
    [Injectable(InjectionType = InjectionType.Singleton)]
    public class CraftQueueService(
        CraftQueueStore craftQueueStore,
        HideoutTable hideoutTable,
        TemplateTable templateTable,
        ItemHelper itemHelper,
        HideoutHelper hideoutHelper,
        ProfileHelper profileHelper,
        FenceService fenceService,
        HideoutController hideoutController,
        EventOutputHolder eventOutputHolder,
        RagfairPriceService ragfairPriceService,
        GlobalTable globalTable,
        SaveServer saveServer,
        ILogger<CraftQueueService> logger)
    {
        private const int ClaimLeaseSeconds = 30;
        private const int StartConfirmationSeconds = 120;
        private const int TelemetryFreshSeconds = 35;
        private const int AreaStartGraceSeconds = 15;
        private const int EnvironmentalRetrySeconds = 10;
        private const int MaximumFastDeferrals = 3;
        private const int RaidHandoverSeconds = 5;
        private const int RaidPollRecoverySeconds = 30;
        private const int MaximumRaidSeconds = 3 * 60 * 60;

        private const int CollectRetrySeconds = 60;
        private const int CommandRetentionSeconds = 300;
        private const int MaximumPendingCommands = 100;
        private const int MaximumQueueEntries = 1000;
        private const int MaximumTelemetryProductions = 64;
        private const int MaximumAvailableRecipes = 6000;
        private const int MaximumReportedStations = 64;
        private const int ToolRecheckSeconds = 30;
        private const int RaidOutcomeSettleSeconds = 5;

        private const string StationPowerMessage = "Waiting for power: this station needs a running generator to craft.";
        private const string StationNotBuiltMessage = "Waiting for construction: this station has not been built yet.";
        private const string StationNotReadyError = "This recipe needs a station level you have not built yet.";
        private const int MaximumStationSlots = 8;

        private readonly ConcurrentDictionary<string, SessionRuntime> sessions = new(StringComparer.Ordinal);
        private readonly object recipeCacheLock = new();
        private Dictionary<string, List<RecipeInfo>>? cachedRecipes;
        private Dictionary<string, RecipeInfo>? cachedRecipeLookup;
        private Dictionary<string, HideoutProduction>? cachedProductionLookup;
        private Dictionary<string, List<Requirement>>? cachedRequirementSources;
        private HashSet<string>? cachedScavRecipeIds;

        private const string ScavCaseCategory = "Scav Case";
        private long cachedRecipeFingerprint = -1;
        private long recipeFingerprintCheckedAtMs = -1;

        private const int RecipeFingerprintIntervalMs = 1000;

        public QueueOperationResult CreateEnqueueCommand(MongoId sessionId, string recipeId)
        {
            if (string.IsNullOrWhiteSpace(recipeId) || GetRecipeById(recipeId) == null)
                return QueueOperationResult.Fail("Recipe not found.");

            SessionRuntime runtime = getRuntime(sessionId);
            lock (runtime.Sync)
            {
                long now = unixNow();
                cleanupRuntime(runtime, now);
                if (runtime.InRaid)
                    return enqueueDuringRaid(sessionId, runtime, recipeId, now);
                if (!hasFreshTelemetry(runtime, now))
                    return QueueOperationResult.Fail("The selected profile is not connected to the CraftQueue client.");
                if (!runtime.Telemetry!.AvailableRecipeIds.Contains(recipeId))
                    return QueueOperationResult.Fail("This recipe is not available for the selected profile.");
                if (!stationReadyFor(sessionId, recipeId))
                    return QueueOperationResult.Fail(StationNotReadyError);
                if (countQueueEntries(craftQueueStore.Get(sessionId)) >= MaximumQueueEntries)
                    return QueueOperationResult.Fail($"The queue limit of {MaximumQueueEntries} entries has been reached.");

                return addCommand(runtime, ClientCommandKind.Enqueue, recipeId, null, now, 120);
            }
        }

        public QueueOperationResult CreateCancelActiveCommand(MongoId sessionId, string recipeId, string instanceId)
        {
            if (string.IsNullOrWhiteSpace(recipeId) || string.IsNullOrWhiteSpace(instanceId))
                return QueueOperationResult.Fail("The active production could not be identified.");

            SessionRuntime runtime = getRuntime(sessionId);
            lock (runtime.Sync)
            {
                long now = unixNow();
                cleanupRuntime(runtime, now);
                if (runtime.InRaid)
                    return QueueOperationResult.Fail("An active craft cannot be aborted safely while EFT is in a raid.");
                if (isScavRecipe(recipeId))
                    return QueueOperationResult.Fail("A running scav case cannot be aborted.");
                if (!hasFreshTelemetry(runtime, now))
                    return QueueOperationResult.Fail("The selected profile is not connected to the CraftQueue client.");

                bool exists = runtime.Telemetry!.Productions.Any(
                    production => production.RecipeId == recipeId && production.InstanceId == instanceId);
                if (!exists)
                    return QueueOperationResult.Fail("That production is no longer active.");

                ClientCommand? existing = runtime.Commands.Values.FirstOrDefault(command =>
                    command.Kind == ClientCommandKind.CancelActive
                    && command.Status != ClientCommandStatus.Completed
                    && command.InstanceId == instanceId);
                if (existing != null)
                    return QueueOperationResult.Ok(existing.CommandId);

                return addCommand(runtime, ClientCommandKind.CancelActive, recipeId, instanceId, now, 60);
            }
        }

        public QueueOperationResult CompleteClientCommand(MongoId sessionId, ClientCommandResultRequestData result)
        {
            if (string.IsNullOrWhiteSpace(result.CommandId))
                return QueueOperationResult.Fail("Missing command id.");

            SessionRuntime runtime = getRuntime(sessionId);
            lock (runtime.Sync)
            {
                long now = unixNow();
                cleanupRuntime(runtime, now);
                if (!runtime.Commands.TryGetValue(result.CommandId, out ClientCommand? command))
                    return QueueOperationResult.Fail("The command is unknown or has expired.");
                if (command.Status == ClientCommandStatus.Completed)
                    return command.Success == true
                        ? QueueOperationResult.Ok(command.CommandId)
                        : QueueOperationResult.Fail(command.Error ?? "The command failed.");

                if (result.Success && command.Kind == ClientCommandKind.Enqueue)
                {
                    RecipeInfo? recipe = GetRecipeById(command.RecipeId);
                    if (recipe == null)
                    {
                        completeCommand(command, false, "Recipe metadata is no longer available.", now);
                        return QueueOperationResult.Fail(command.Error ?? "Recipe metadata is no longer available.");
                    }

                    CraftQueueData data = craftQueueStore.Get(sessionId);
                    if (countQueueEntries(data) >= MaximumQueueEntries)
                    {
                        completeCommand(command, false, $"The queue limit of {MaximumQueueEntries} entries has been reached.", now);
                        return QueueOperationResult.Fail(command.Error ?? "The queue limit has been reached.");
                    }

                    if (appendQueueEntry(data, recipe, command.CommandId, now, out int queueCount))
                    {
                        craftQueueStore.Set(sessionId);
                        logger.LogInformation(
                            "[CraftQueue] Enqueued {RecipeId} in area {Area} (queue size: {Count}).",
                            command.RecipeId,
                            (HideoutAreas)recipe.AreaType,
                            queueCount);
                    }
                }

                completeCommand(command, result.Success, result.Success ? null : sanitizeError(result.Error), now);
                return result.Success
                    ? QueueOperationResult.Ok(command.CommandId)
                    : QueueOperationResult.Fail(command.Error ?? "The client rejected the command.");
            }
        }

        public ClientPollResponse Poll(MongoId sessionId, ClientPollRequestData request)
        {
            SessionRuntime runtime = getRuntime(sessionId);
            lock (runtime.Sync)
            {
                long now = unixNow();
                bool needRecipeIds = false;
                HashSet<string> availableRecipeIds;
                bool recipeListKnown;
                if (request.AvailableRecipeIds != null)
                {
                    availableRecipeIds = request.AvailableRecipeIds
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Distinct(StringComparer.Ordinal)
                        .Take(MaximumAvailableRecipes)
                        .ToHashSet(StringComparer.Ordinal);
                    runtime.RecipeIdsHash = request.RecipeIdsHash;
                    recipeListKnown = true;
                }
                else if (!string.IsNullOrEmpty(request.RecipeIdsHash)
                    && request.RecipeIdsHash == runtime.RecipeIdsHash
                    && runtime.Telemetry != null)
                {
                    availableRecipeIds = runtime.Telemetry.AvailableRecipeIds;
                    recipeListKnown = runtime.Telemetry.RecipeListKnown;
                }
                else
                {
                    availableRecipeIds = runtime.Telemetry?.AvailableRecipeIds ?? new HashSet<string>(StringComparer.Ordinal);
                    recipeListKnown = runtime.Telemetry?.RecipeListKnown == true;
                    needRecipeIds = true;
                }

                runtime.Telemetry = new ClientTelemetrySnapshot
                {
                    ReceivedAt = now,
                    Productions = sanitizeProductions(request.Productions),
                    AreaSlots = sanitizeAreaSlots(request.AreaSlots),
                    AvailableRecipeIds = availableRecipeIds,
                    RecipeListKnown = recipeListKnown
                };

                cleanupRuntime(runtime, now);
                CraftQueueData data = craftQueueStore.Get(sessionId);
                ensureLedgerReconciled(sessionId, runtime, data);
                if (runtime.InRaid)
                {
                    if (now - runtime.RaidStateChangedAt < RaidPollRecoverySeconds)
                    {
                        return new ClientPollResponse
                        {
                            QueueEntries = createQueueView(data),
                            NeedRecipeIds = needRecipeIds
                        };
                    }

                    runtime.InRaid = false;
                    runtime.RaidStateChangedAt = now;
                    discardRaidOutput(sessionId);
                    logger.LogWarning(
                        "[CraftQueue] EFT resumed polling for profile {ProfileId} without a raid-end callback; the client executor has taken over.",
                        sessionId);
                }

                bool changed = expireAmbiguousEntries(sessionId, runtime, data, now);
                changed |= reconcileConfirmedProductions(data, runtime, now);
                if (now - runtime.RaidStateChangedAt >= RaidOutcomeSettleSeconds)
                    changed |= settleRaidStarts(sessionId, data, now);

                List<ClientCommand> commands = getCommandsForDelivery(runtime, now);
                bool claimChanged;
                QueueClaim? claim = claimNext(sessionId, data, runtime, runtime.Telemetry, now, out claimChanged);
                changed |= claimChanged;

                if (changed)
                    craftQueueStore.Set(sessionId);

                return new ClientPollResponse
                {
                    Commands = commands.Select(command => new ClientCommandDelivery
                    {
                        CommandId = command.CommandId,
                        Kind = command.Kind.ToString(),
                        RecipeId = command.RecipeId,
                        InstanceId = command.InstanceId
                    }).ToList(),
                    QueueEntries = createQueueView(data),
                    Claim = claim,
                    NeedRecipeIds = needRecipeIds
                };
            }
        }

        public bool AcknowledgeClaim(MongoId sessionId, QueueAckRequestData acknowledgement)
        {
            if (string.IsNullOrWhiteSpace(acknowledgement.QueueId))
                return false;

            SessionRuntime runtime = getRuntime(sessionId);
            lock (runtime.Sync)
            {
                long now = unixNow();
                cleanupRuntime(runtime, now);
                if (runtime.RecentlyConfirmedQueueIds.ContainsKey(acknowledgement.QueueId))
                    return true;

                CraftQueueData data = craftQueueStore.Get(sessionId);
                QueuedProductionRequest? entry = findQueueEntry(data, acknowledgement.QueueId);
                if (entry == null || entry.Status is not (QueueEntryStatus.Claimed or QueueEntryStatus.Starting))
                    return false;

                entry.UpdatedAt = now;
                if (acknowledgement.Success)
                {
                    entry.Status = QueueEntryStatus.Starting;
                    entry.LeaseUntil = now + StartConfirmationSeconds;
                    entry.RetryAt = null;
                    entry.LastError = null;
                    entry.AwaitingMaterials = false;
                    entry.DeferralCount = 0;
                    if (GetRecipeById(entry.RecipeId) is RecipeInfo startedRecipe)
                        runtime.AreaStartedAt[startedRecipe.AreaType] = now;
                }
                else if (string.Equals(acknowledgement.ErrorCode, "recipe_unavailable", StringComparison.Ordinal))
                {
                    entry.Status = QueueEntryStatus.NeedsReview;
                    entry.LeaseUntil = null;
                    entry.RetryAt = null;
                    entry.AwaitingMaterials = false;
                    entry.LastError = sanitizeError(acknowledgement.Error)
                        ?? "The recipe is no longer available for this profile.";
                }
                else
                {
                    entry.Status = QueueEntryStatus.Queued;
                    entry.LeaseUntil = null;
                    entry.AwaitingMaterials = isMaterialShortage(acknowledgement.ErrorCode);
                    if (isEnvironmentalFailure(acknowledgement.ErrorCode) && entry.DeferralCount < MaximumFastDeferrals)
                    {
                        entry.DeferralCount++;
                        entry.RetryAt = now + EnvironmentalRetrySeconds;
                    }
                    else
                    {
                        entry.AttemptCount++;
                        entry.RetryAt = now + retryDelaySeconds(entry.AttemptCount);
                    }
                    entry.LastError = sanitizeError(acknowledgement.Error)
                        ?? "The craft could not be started yet; CraftQueue will retry it.";
                }

                craftQueueStore.Set(sessionId);
                return true;
            }
        }

        public bool ConfirmStarted(MongoId sessionId, string recipeId)
        {
            RecipeInfo? recipe = GetRecipeById(recipeId);
            if (recipe == null)
                return false;

            bool confirmed = confirmStartedEntry(sessionId, recipeId, recipe);
            if (confirmed)
            {
                SessionRuntime runtime = getRuntime(sessionId);
                lock (runtime.Sync)
                    requestProfileSave(sessionId, runtime);
            }

            return confirmed;
        }
        public void NotifyStockGrown(MongoId sessionId)
        {
            SessionRuntime runtime = getRuntime(sessionId);
            lock (runtime.Sync)
            {
                CraftQueueData data = craftQueueStore.Get(sessionId);
                int released = releaseMaterialWaits(data, unixNow());
                if (released == 0)
                    return;

                craftQueueStore.Set(sessionId);
                logger.LogDebug(
                    "[CraftQueue] A craft was collected for profile {ProfileId}; {Count} entries waiting for materials are retried now.",
                    sessionId,
                    released);
            }
        }

        private bool confirmStartedEntry(MongoId sessionId, string recipeId, RecipeInfo recipe)
        {
            SessionRuntime runtime = getRuntime(sessionId);
            lock (runtime.Sync)
            {
                CraftQueueData data = craftQueueStore.Get(sessionId);
                if (!data.AreaQueues.TryGetValue((HideoutAreas)recipe.AreaType, out LinkedList<QueuedProductionRequest>? queue))
                    return false;

                QueuedProductionRequest? entry = queue.FirstOrDefault(
                    queued => queued.RecipeId == recipeId
                        && queued.Status is QueueEntryStatus.Claimed or QueueEntryStatus.Starting);
                if (entry == null)
                    return false;

                long now = unixNow();
                queue.Remove(entry);
                Production? started = readProduction(sessionId, recipeId);
                addStartLedger(
                    data,
                    runtime,
                    entry,
                    recipe.AreaType,
                    started?.StartTimestamp ?? 0,
                    raidStart: runtime.InRaid,
                    productionSeconds: started?.ProductionTime ?? 0);
                runtime.RecentlyConfirmedQueueIds[entry.QueueId] = now + CommandRetentionSeconds;
                runtime.AreaStartedAt[recipe.AreaType] = now;
                craftQueueStore.Set(sessionId);
                logger.LogInformation("[CraftQueue] Confirmed queued craft {RecipeId} and removed queue entry {QueueId}.", recipeId, entry.QueueId);
                return true;
            }
        }
        private static void addStartLedger(
            CraftQueueData data,
            SessionRuntime runtime,
            QueuedProductionRequest entry,
            int areaType,
            long startTimestamp,
            bool raidStart = false,
            double productionSeconds = 0)
        {
            data.PendingStartConfirmations.Add(new PendingStartConfirmation
            {
                QueueId = entry.QueueId,
                RecipeId = entry.RecipeId,
                AreaType = areaType,
                StartTimestamp = startTimestamp,
                Sequence = ++runtime.ConfirmSequence,
                ConfirmedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                RaidStart = raidStart,
                ProductionSeconds = productionSeconds
            });
        }
        internal static bool isSettledBySave(PendingStartConfirmation record, long coveredThroughSequence)
        {
            return record.Sequence <= coveredThroughSequence && !record.RaidStart;
        }
        private Production? readProduction(MongoId sessionId, string recipeId)
        {
            try
            {
                Dictionary<MongoId, Production?>? productions = getPmcData(sessionId).Hideout?.Production;
                if (productions != null
                    && productions.TryGetValue(new MongoId(recipeId), out Production? production))
                    return production;
            }
            catch
            {
            }
            return null;
        }
        private void requestProfileSave(MongoId sessionId, SessionRuntime runtime)
        {
            if (runtime.ProfileSaveQueued)
                return;
            runtime.ProfileSaveQueued = true;
            Task previous = runtime.ProfileSaveTask;
            runtime.ProfileSaveTask = Task.Run(() => runProfileSave(previous, sessionId, runtime));
        }

        private async Task runProfileSave(Task previous, MongoId sessionId, SessionRuntime runtime)
        {
            try { await previous.ConfigureAwait(false); }
            catch { /* logged by its own run */ }

            long coveredThroughSequence;
            lock (runtime.Sync)
            {
                runtime.ProfileSaveQueued = false;
                coveredThroughSequence = runtime.ConfirmSequence;
            }

            var timer = Stopwatch.StartNew();
            try
            {
                await saveServer.SaveProfileAsync(sessionId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                int attempt;
                lock (runtime.Sync)
                    attempt = ++runtime.ProfileSaveFailures;

                if (attempt <= 3)
                {
                    logger.LogWarning(ex,
                        "[CraftQueue] Deferred profile save failed for {ProfileId} (attempt {Attempt}); retrying.",
                        sessionId, attempt);
                    await Task.Delay(TimeSpan.FromSeconds(5 * attempt)).ConfigureAwait(false);
                    lock (runtime.Sync)
                        requestProfileSave(sessionId, runtime);
                }
                else
                {
                    logger.LogError(ex,
                        "[CraftQueue] Deferred profile save keeps failing for {ProfileId}; clearing the start ledger to avoid resurrecting finished crafts. SPT's own autosave remains responsible for the profile.",
                        sessionId);
                    lock (runtime.Sync)
                    {
                        runtime.ProfileSaveFailures = 0;
                        CraftQueueData stale = craftQueueStore.Get(sessionId);
                        if (stale.PendingStartConfirmations.RemoveAll(record => isSettledBySave(record, coveredThroughSequence)) > 0)
                            craftQueueStore.Set(sessionId);
                    }
                }
                return;
            }
            timer.Stop();

            if (timer.ElapsedMilliseconds > 1000)
                logger.LogWarning(
                    "[CraftQueue] Profile save took {Ms} ms for {ProfileId} - a very large (modded) profile makes every save this expensive.",
                    timer.ElapsedMilliseconds,
                    sessionId);
            else
                logger.LogDebug("[CraftQueue] Profile save took {Ms} ms for {ProfileId}.", timer.ElapsedMilliseconds, sessionId);

            lock (runtime.Sync)
            {
                runtime.ProfileSaveFailures = 0;
                CraftQueueData data = craftQueueStore.Get(sessionId);
                int cleared = data.PendingStartConfirmations.RemoveAll(record => isSettledBySave(record, coveredThroughSequence));
                if (cleared > 0)
                    craftQueueStore.Set(sessionId);
            }
        }
        private void ensureLedgerReconciled(MongoId sessionId, SessionRuntime runtime, CraftQueueData data)
        {
            if (runtime.LedgerReconciled)
                return;
            runtime.LedgerReconciled = true;
            if (data.PendingStartConfirmations.Count == 0)
                return;

            Dictionary<MongoId, Production?>? productions = null;
            try
            {
                productions = getPmcData(sessionId).Hideout?.Production;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[CraftQueue] Could not read the profile to reconcile the start ledger for {ProfileId}.", sessionId);
                return;
            }

            bool changed = false;
            foreach (PendingStartConfirmation record in data.PendingStartConfirmations.Where(record => !record.RaidStart).ToArray())
            {
                bool present = productions != null
                    && productions.TryGetValue(new MongoId(record.RecipeId), out Production? production)
                    && production != null;
                if (present && record.StartTimestamp > 0)
                {
                    productions!.TryGetValue(new MongoId(record.RecipeId), out Production? matched);
                    present = (matched?.StartTimestamp ?? 0) >= record.StartTimestamp;
                }

                if (!present)
                {
                    var restored = new QueuedProductionRequest
                    {
                        QueueId = record.QueueId,
                        RecipeId = record.RecipeId,
                        Status = QueueEntryStatus.Queued
                    };
                    LinkedList<QueuedProductionRequest> queue = getOrCreateQueue(data, (HideoutAreas)record.AreaType);
                    if (!queue.Any(entry => entry.QueueId == record.QueueId))
                    {
                        queue.AddFirst(restored);
                        logger.LogWarning(
                            "[CraftQueue] Restored craft {RecipeId}: the server stopped before the profile persisted its start.",
                            record.RecipeId);
                    }
                }

                data.PendingStartConfirmations.Remove(record);
                changed = true;
            }

            if (changed)
                craftQueueStore.Set(sessionId);
        }

        internal enum RaidStartOutcome
        {
            Kept,
            RolledBack,
            Unclear
        }
        internal static RaidStartOutcome classifyRaidStart(PendingStartConfirmation record, Production? production, long nowSeconds)
        {
            if (production != null
                && (record.StartTimestamp <= 0 || (production.StartTimestamp ?? 0) >= record.StartTimestamp))
                return RaidStartOutcome.Kept;

            if (record.StartTimestamp > 0
                && record.ProductionSeconds > 0
                && nowSeconds < record.StartTimestamp + (long)Math.Ceiling(record.ProductionSeconds))
                return RaidStartOutcome.RolledBack;

            return RaidStartOutcome.Unclear;
        }
        private bool settleRaidStarts(MongoId sessionId, CraftQueueData data, long now)
        {
            PendingStartConfirmation[] raidStarts = data.PendingStartConfirmations.Where(record => record.RaidStart).ToArray();
            if (raidStarts.Length == 0)
                return false;

            Dictionary<MongoId, Production?>? productions;
            try
            {
                productions = getPmcData(sessionId).Hideout?.Production;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[CraftQueue] Could not read the profile to settle the raid's crafts for {ProfileId}.", sessionId);
                return false;
            }

            foreach (PendingStartConfirmation record in raidStarts)
            {
                Production? production = null;
                productions?.TryGetValue(new MongoId(record.RecipeId), out production);
                RaidStartOutcome outcome = classifyRaidStart(record, production, now);
                LinkedList<QueuedProductionRequest> queue = getOrCreateQueue(data, (HideoutAreas)record.AreaType);
                bool alreadyQueued = queue.Any(entry => entry.QueueId == record.QueueId);

                if (outcome == RaidStartOutcome.RolledBack && !alreadyQueued)
                {
                    queue.AddFirst(new QueuedProductionRequest
                    {
                        QueueId = record.QueueId,
                        RecipeId = record.RecipeId,
                        Status = QueueEntryStatus.Queued,
                        UpdatedAt = now
                    });
                    logger.LogWarning(
                        "[CraftQueue] Re-queued craft {RecipeId}: it was started during the raid, but the profile after the raid no longer has it (a mod restored the pre-raid profile). Its materials came back with it.",
                        record.RecipeId);
                }
                else if (outcome == RaidStartOutcome.Unclear && !alreadyQueued)
                {
                    queue.AddLast(new QueuedProductionRequest
                    {
                        QueueId = record.QueueId,
                        RecipeId = record.RecipeId,
                        Status = QueueEntryStatus.NeedsReview,
                        UpdatedAt = now,
                        LastError = "Started during the raid, but no longer in the hideout afterwards. Retry it if its materials are back in the stash."
                    });
                    logger.LogWarning(
                        "[CraftQueue] Craft {RecipeId} was started during the raid but is gone from the profile afterwards; it may have been collected or rolled back, so it waits for review.",
                        record.RecipeId);
                }

                data.PendingStartConfirmations.Remove(record);
            }

            return true;
        }
        private void settlePreviousRaid(MongoId sessionId)
        {
            CraftQueueData data = craftQueueStore.Get(sessionId);
            if (settleRaidStarts(sessionId, data, unixNow()))
                craftQueueStore.Set(sessionId);
        }

        public void SetRaidState(MongoId sessionId, bool inRaid)
        {
            SessionRuntime runtime = getRuntime(sessionId);
            bool changed;
            lock (runtime.Sync)
            {
                if (runtime.InRaid == inRaid)
                {
                    if (inRaid)
                    {
                        settlePreviousRaid(sessionId);
                        runtime.RaidStateChangedAt = unixNow();
                    }
                    return;
                }

                long now = unixNow();
                runtime.InRaid = inRaid;
                runtime.RaidStateChangedAt = now;
                changed = false;

                if (inRaid)
                {
                    settlePreviousRaid(sessionId);
                    CraftQueueData data = craftQueueStore.Get(sessionId);
                    changed = completePendingCommandsForRaid(sessionId, runtime, data, now);
                    if (changed)
                        craftQueueStore.Set(sessionId);
                }
                else
                {
                    discardRaidOutput(sessionId);
                }
            }

            logger.LogInformation(
                inRaid
                    ? "[CraftQueue] Raid handover enabled; the server will process the validated queue for profile {ProfileId}."
                    : "[CraftQueue] Raid handover ended; EFT will resume queue execution for profile {ProfileId}.",
                sessionId);
        }
        private void discardRaidOutput(MongoId sessionId)
        {
            try
            {
                eventOutputHolder.ResetOutput(sessionId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[CraftQueue] Could not clear the raid item-event output for {ProfileId}.", sessionId);
            }
        }

        public IReadOnlyList<MongoId> GetRaidSessions()
        {
            var result = new List<MongoId>();
            long now = unixNow();
            foreach ((string profileId, SessionRuntime runtime) in sessions)
            {
                var sessionId = new MongoId(profileId);
                lock (runtime.Sync)
                {
                    if (!runtime.InRaid)
                        continue;
                    if (now - runtime.RaidStateChangedAt > MaximumRaidSeconds)
                    {
                        runtime.InRaid = false;
                        runtime.RaidStateChangedAt = now;
                        logger.LogInformation(
                            "[CraftQueue] Profile {ProfileId} never reported the end of its raid; the server handover was stopped.",
                            sessionId);
                        continue;
                    }

                    result.Add(sessionId);
                }
            }

            return result;
        }

        public bool ProcessRaidQueues(MongoId sessionId)
        {
            SessionRuntime runtime = getRuntime(sessionId);
            lock (runtime.Sync)
            {
                long now = unixNow();
                if (!runtime.InRaid || now - runtime.RaidStateChangedAt < RaidHandoverSeconds)
                    return false;

                cleanupRuntime(runtime, now);
                PmcData pmcData = getPmcData(sessionId);
                if (pmcData.Hideout?.Production == null || pmcData.Inventory?.Items == null)
                    return false;

                CraftQueueData data = craftQueueStore.Get(sessionId);
                ensureLedgerReconciled(sessionId, runtime, data);
                if (!hasRaidWork(data, pmcData))
                    return false;

                hideoutHelper.UpdatePlayerHideout(sessionId);

                bool changed = false;
                if (reconcileRaidHandover(sessionId, runtime, data, pmcData, now))
                {
                    craftQueueStore.Set(sessionId);
                    changed = true;
                }

                if (collectCompletedProductions(sessionId, runtime, data, pmcData, now))
                {
                    requestProfileSave(sessionId, runtime);
                    changed = true;
                }

                if (startQueuedProductions(sessionId, runtime, data, pmcData, now))
                    changed = true;

                return changed;
            }
        }
        private bool hasRaidWork(CraftQueueData data, PmcData pmcData)
        {
            if (data.PendingStartConfirmations.Count > 0)
                return true;
            if (data.AreaQueues.Values.Any(queue => queue.Count > 0))
                return true;

            Dictionary<MongoId, Production?>? productions = pmcData.Hideout?.Production;
            if (productions == null)
                return false;
            foreach ((MongoId productionId, Production? production) in productions)
            {
                if (production == null)
                    continue;
                HideoutProduction? recipe = getProductionRecipe(productionId.ToString());
                if (recipe != null && recipe.Continuous != true)
                    return true;
            }
            return false;
        }
        public QueueOperationResult DismissCommand(MongoId sessionId, string commandId)
        {
            if (string.IsNullOrWhiteSpace(commandId))
                return QueueOperationResult.Fail("Missing command id.");

            SessionRuntime runtime = getRuntime(sessionId);
            lock (runtime.Sync)
            {
                if (!runtime.Commands.TryGetValue(commandId, out ClientCommand? command))
                    return QueueOperationResult.Ok();
                if (command.Status != ClientCommandStatus.Completed)
                    return QueueOperationResult.Fail("This command is still being delivered to EFT.");

                runtime.Commands.Remove(commandId);
                return QueueOperationResult.Ok();
            }
        }

        public QueueOperationResult CancelQueued(MongoId sessionId, string queueId)
        {
            SessionRuntime runtime = getRuntime(sessionId);
            lock (runtime.Sync)
            {
                CraftQueueData data = craftQueueStore.Get(sessionId);
                foreach (LinkedList<QueuedProductionRequest> queue in data.AreaQueues.Values)
                {
                    QueuedProductionRequest? entry = queue.FirstOrDefault(item => item.QueueId == queueId);
                    if (entry == null)
                        continue;
                    if (entry.Status is QueueEntryStatus.Claimed or QueueEntryStatus.Starting)
                        return QueueOperationResult.Fail("This craft is already being started and can no longer be removed safely.");

                    queue.Remove(entry);
                    craftQueueStore.Set(sessionId);
                    return QueueOperationResult.Ok();
                }
            }

            return QueueOperationResult.Fail("Queue entry not found.");
        }

        public QueueOperationResult RetryQueued(MongoId sessionId, string queueId)
        {
            SessionRuntime runtime = getRuntime(sessionId);
            lock (runtime.Sync)
            {
                CraftQueueData data = craftQueueStore.Get(sessionId);
                QueuedProductionRequest? entry = findQueueEntry(data, queueId);
                if (entry == null)
                    return QueueOperationResult.Fail("Queue entry not found.");
                if (entry.Status != QueueEntryStatus.NeedsReview)
                    return QueueOperationResult.Fail("Only entries marked for review can be retried manually.");

                entry.Status = QueueEntryStatus.Queued;
                entry.LeaseUntil = null;
                entry.RetryAt = null;
                entry.LastError = null;
                entry.AwaitingMaterials = false;
                entry.AttemptCount = 0;
                entry.DeferralCount = 0;
                entry.UpdatedAt = unixNow();
                craftQueueStore.Set(sessionId);
                return QueueOperationResult.Ok();
            }
        }

        public CraftQueueState GetState(MongoId sessionId)
        {
            SessionRuntime runtime = getRuntime(sessionId);
            CraftQueueState state;
            HashSet<string>? availabilityScope;
            lock (runtime.Sync)
            {
                long now = unixNow();
                cleanupRuntime(runtime, now);
                CraftQueueData data = craftQueueStore.Get(sessionId);
                ensureLedgerReconciled(sessionId, runtime, data);
                if (!runtime.InRaid && expireAmbiguousEntries(sessionId, runtime, data, now))
                    craftQueueStore.Set(sessionId);

                bool online = hasFreshTelemetry(runtime, now);
                bool recipesKnown = runtime.Telemetry?.RecipeListKnown == true;
                List<ActiveProductionView> active;
                bool profileView = false;
                if (online && !runtime.InRaid)
                {
                    ClientTelemetrySnapshot telemetry = runtime.Telemetry!;
                    HashSet<HideoutAreas> needPower = getStationsNeedingPower();
                    active = telemetry.Productions.Select(production =>
                    {
                        RecipeInfo? recipe = GetRecipeById(production.RecipeId);
                        telemetry.AreaSlots.TryGetValue(production.AreaType, out AreaSlotTelemetry? slot);
                        return new ActiveProductionView
                        {
                            RecipeId = production.RecipeId,
                            ProductName = recipe?.ProductName ?? production.RecipeId,
                            AreaType = production.AreaType,
                            TimeLeft = production.TimeLeft,
                            ProductionTime = production.ProductionTime,
                            ProgressRate = production.ProgressRate,
                            Slowed = slowedByPowerFromTelemetry(
                                production.ProgressRate,
                                recipe?.IsScavCase == true,
                                needPower.Contains((HideoutAreas)production.AreaType),
                                slot),
                            InstanceId = production.InstanceId
                        };
                    }).ToList();
                    if (active.Count == 0)
                    {
                        active = createServerActiveProductionView(sessionId, now);
                        profileView = active.Count > 0;
                    }
                }
                else
                {
                    active = createServerActiveProductionView(sessionId, now);
                    profileView = !runtime.InRaid;
                }
                List<string> availableRecipeIds = recipesKnown
                    ? runtime.Telemetry!.AvailableRecipeIds.Order(StringComparer.Ordinal).ToList()
                    : [];

                state = new CraftQueueState
                {
                    ClientOnline = online,
                    RaidAutomationActive = runtime.InRaid,
                    ProfileView = profileView,
                    RecipeListAvailable = recipesKnown,
                    ActiveProductions = active,
                    AvailableRecipeIds = availableRecipeIds,
                    QueueEntries = createQueueView(data),
                    Commands = runtime.Commands.Values
                        .Where(command => command.CreatedAt >= now - CommandRetentionSeconds)
                        .OrderByDescending(command => command.CreatedAt)
                        .Take(20)
                        .Select(copyCommand)
                        .ToList()
                };

                availabilityScope = recipesKnown
                    ? new HashSet<string>(runtime.Telemetry!.AvailableRecipeIds, StringComparer.Ordinal)
                    : null;
            }
            state.MaterialAvailability = getMaterialAvailabilityCached(sessionId, runtime, availabilityScope);
            state.RequirementNeeds = getRequirementNeeds(sessionId);
            state.CraftTimes = getCraftTimes(sessionId);
            return state;
        }
        private Dictionary<string, int>? getCraftTimes(MongoId sessionId)
        {
            try
            {
                _ = GetRecipes();
                List<(string RecipeId, double Seconds, bool ScavCase)> recipes;
                lock (recipeCacheLock)
                {
                    if (cachedProductionLookup == null)
                        return null;
                    recipes = cachedProductionLookup
                        .Select(pair => (
                            pair.Key,
                            orZero(pair.Value.ProductionTime),
                            cachedScavRecipeIds?.Contains(pair.Key) == true))
                        .ToList();
                }

                PmcData pmcData = getPmcData(sessionId);
                var crafting = globalTable.Configuration?.SkillsSettings?.Crafting;
                double craftReduction = pmcData.GetSkillBonusMultipliedBySkillLevel(
                    SkillTypes.Crafting,
                    crafting?.ProductionTimeReductionPerLevel ?? 0);
                double scavCaseReduction = pmcData.GetSkillBonusMultipliedBySkillLevel(
                    SkillTypes.Crafting,
                    crafting?.CraftTimeReductionPerLevel ?? 0);
                double? fenceModifier = fenceService.GetFenceInfo(pmcData)?.ScavCaseTimeModifier;
                bool developerProfile = profileHelper.IsDeveloperAccount(sessionId);

                Dictionary<string, int>? result = null;
                foreach ((string recipeId, double seconds, bool scavCase) in recipes)
                {
                    int adjusted = scavCase
                        ? adjustedScavCaseSeconds(seconds, scavCaseReduction, fenceModifier, developerProfile)
                        : adjustedCraftSeconds(seconds, craftReduction, developerProfile);
                    if (adjusted == (int)seconds)
                        continue;
                    result ??= new Dictionary<string, int>(StringComparer.Ordinal);
                    result[recipeId] = adjusted;
                }
                return result;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "[CraftQueue] Per-profile craft times for {ProfileId} could not be computed.", sessionId);
                return null;
            }
        }
        internal static int adjustedCraftSeconds(double baseSeconds, double craftingReduction, bool developerProfile)
        {
            double seconds = baseSeconds - baseSeconds * craftingReduction;
            if (seconds > 0 && developerProfile)
                seconds = 40;
            if (seconds < 5)
                seconds = 5;
            return (int)Math.Round(seconds);
        }
        internal static int adjustedScavCaseSeconds(
            double baseSeconds,
            double craftingReduction,
            double? fenceModifier,
            bool developerProfile)
        {
            if (developerProfile)
                return 40;
            double seconds = baseSeconds - baseSeconds * craftingReduction;
            return (int)(fenceModifier.HasValue ? seconds * fenceModifier.Value : seconds);
        }
        private Dictionary<string, List<int>>? getRequirementNeeds(MongoId sessionId)
        {
            try
            {
                _ = GetRecipes();
                List<(string RecipeId, List<Requirement> Sources)> scavRuns;
                lock (recipeCacheLock)
                {
                    if (cachedScavRecipeIds == null || cachedRequirementSources == null)
                        return null;
                    scavRuns = cachedScavRecipeIds
                        .Where(cachedRequirementSources.ContainsKey)
                        .Select(recipeId => (recipeId, cachedRequirementSources[recipeId]))
                        .ToList();
                }

                Func<Requirement, int> cost = scavCaseCostFor(getPmcData(sessionId));
                Dictionary<string, List<int>>? result = null;
                foreach ((string recipeId, List<Requirement> sources) in scavRuns)
                {
                    List<int> needs = sources.Select(cost).ToList();
                    if (needs.SequenceEqual(sources.Select(requirementCount)))
                        continue;
                    result ??= new Dictionary<string, List<int>>(StringComparer.Ordinal);
                    result[recipeId] = needs;
                }
                return result;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "[CraftQueue] Per-profile requirement counts for {ProfileId} could not be computed.", sessionId);
                return null;
            }
        }

        private Dictionary<string, List<int>> getMaterialAvailabilityCached(
            MongoId sessionId,
            SessionRuntime runtime,
            HashSet<string>? scope)
        {
            const long CacheMilliseconds = 5000;
            string cacheKey = scope == null
                ? "*"
                : scope.Count + ":" + string.Join(",", scope.Order(StringComparer.Ordinal)).GetHashCode();
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            lock (runtime.Sync)
            {
                if (runtime.AvailabilityCache != null
                    && runtime.AvailabilityCacheKey == cacheKey
                    && nowMs - runtime.AvailabilityCacheAtMs < CacheMilliseconds)
                    return runtime.AvailabilityCache;
            }

            var timer = Stopwatch.StartNew();
            Dictionary<string, List<int>>? result = computeMaterialAvailability(sessionId, scope);
            timer.Stop();

            if (result == null)
            {
                lock (runtime.Sync)
                    return runtime.AvailabilityCache ?? [];
            }

            logger.LogDebug(
                "[CraftQueue] Material availability computed in {Ms} ms for {Count} recipes.",
                timer.ElapsedMilliseconds,
                result.Count);

            lock (runtime.Sync)
            {
                runtime.AvailabilityCache = result;
                runtime.AvailabilityCacheKey = cacheKey;
                runtime.AvailabilityCacheAtMs = nowMs;
            }

            return result;
        }
        public Dictionary<string, List<int>> GetMaterialAvailability(MongoId sessionId)
        {
            return computeMaterialAvailability(sessionId, null) ?? [];
        }
        private Dictionary<string, List<int>>? computeMaterialAvailability(MongoId sessionId, HashSet<string>? scope)
        {
            try
            {
                PmcData pmcData = getPmcData(sessionId);
                _ = GetRecipes();
                Dictionary<string, List<Requirement>> lookup;
                lock (recipeCacheLock)
                    lookup = cachedRequirementSources == null
                        ? new Dictionary<string, List<Requirement>>(StringComparer.Ordinal)
                        : new Dictionary<string, List<Requirement>>(cachedRequirementSources, StringComparer.Ordinal);

                ServerInventorySnapshot snapshot = createInventorySnapshot(pmcData);
                Dictionary<MongoId, int> heldTools = getToolsHeldByRunningCrafts(pmcData);
                var result = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                foreach ((string recipeId, List<Requirement> requirements) in lookup)
                {
                    if (scope != null && !scope.Contains(recipeId))
                        continue;
                    var counts = new List<int>();
                    foreach (Requirement requirement in requirements)
                    {
                        int available = getSuitableItems(snapshot, requirement).Sum(stackCount);
                        if (requirement.Type == "Tool"
                            && heldTools.TryGetValue(requirement.TemplateId!.Value, out int held))
                            available += held;

                        counts.Add(available);
                    }
                    result[recipeId] = counts;
                }

                return result;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[CraftQueue] Material availability for {ProfileId} could not be computed.", sessionId);
                return null;
            }
        }
        private static List<T>? stableSnapshot<T>(List<T>? source)
        {
            if (source == null)
                return null;

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return new List<T>(source);
                }
                catch (InvalidOperationException) when (attempt < 20)
                {
                    Thread.Sleep(100);
                }
                catch (ArgumentException) when (attempt < 20)
                {
                    Thread.Sleep(100);
                }
            }
        }
        private static void applyEconomics(RecipeInfo info, MongoId endProduct, Func<MongoId, int> getPrice)
        {
            long cost = 0;
            foreach (RecipeRequirement requirement in info.Requirements)
            {
                if (requirement.IsTool)
                    continue;
                cost += (long)getPrice(new MongoId(requirement.TemplateId)) * Math.Max(1, requirement.Count);
            }

            int productPrice = getPrice(endProduct);
            info.MaterialCost = clampToInt(cost);
            if (productPrice <= 0)
            {
                info.ProductValue = 0;
                info.Profit = 0;
                info.ProfitPerHour = 0;
                return;
            }

            long value = (long)productPrice * Math.Max(1, info.ProductCount);
            long profit = value - cost;

            info.ProductValue = clampToInt(value);
            info.Profit = clampToInt(profit);
            info.ProfitPerHour = info.ProductionTime > 0
                ? clampToInt(profit * 3600 / info.ProductionTime)
                : 0;
        }

        private static int clampToInt(long value)
        {
            return (int)Math.Clamp(value, int.MinValue, int.MaxValue);
        }
        private static long recipeFingerprint(List<HideoutProduction>? recipes)
        {
            if (recipes == null)
                return 0;

            long hash = recipes.Count;
            for (int index = 0; index < recipes.Count; index++)
            {
                HideoutProduction? recipe = recipes[index];
                if (recipe == null)
                    continue;

                hash = fold(hash, recipe.Id.GetHashCode());
                hash = fold(hash, recipe.EndProduct.GetHashCode());
                hash = fold(hash, (int)orZero(recipe.ProductionTime));
                hash = fold(hash, orDefault(recipe.Count, 0));
                hash = fold(hash, areaTypeOr(recipe.AreaType, -1));
                hash = fold(hash, recipe.Continuous == true ? 1 : 0);
                hash = fold(hash, recipe.Locked == true ? 1 : 0);

                List<Requirement>? requirements = recipe.Requirements;
                if (requirements == null)
                    continue;

                for (int position = 0; position < requirements.Count; position++)
                {
                    Requirement? requirement = requirements[position];
                    if (requirement == null)
                        continue;

                    hash = fold(hash, requirement.TemplateId.HasValue ? requirement.TemplateId.Value.GetHashCode() : 0);
                    hash = fold(hash, requirement.Count ?? 0);
                    hash = fold(hash, requirement.Type == null ? 0 : requirement.Type.GetHashCode(StringComparison.Ordinal));
                    hash = fold(hash, requirement.IsSpawnedInSession == true ? 1 : 0);
                    hash = fold(hash, requirement.IsFunctional == true ? 1 : 0);
                }
            }

            return hash;
        }

        private static long fold(long hash, int value)
        {
            return unchecked(hash * 31 + value);
        }
        private static double orZero(double? value)
        {
            return value ?? 0;
        }

        private static int orDefault(int? value, int fallback)
        {
            return value ?? fallback;
        }

        private static bool isTrue(bool? value)
        {
            return value ?? false;
        }

        private static bool hasAreaType(HideoutAreas? areaType)
        {
            return areaType.HasValue;
        }

        private static int areaTypeOr(HideoutAreas? areaType, int fallback)
        {
            return areaType.HasValue ? (int)areaType.Value : fallback;
        }
        internal static long scavRecipeFingerprint(List<ScavRecipe>? recipes)
        {
            if (recipes == null)
                return 0;

            long hash = recipes.Count;
            for (int index = 0; index < recipes.Count; index++)
            {
                ScavRecipe? recipe = recipes[index];
                if (recipe == null)
                    continue;

                hash = fold(hash, recipe.Id.GetHashCode());
                hash = fold(hash, (int)orZero(recipe.ProductionTime));
                List<Requirement>? requirements = recipe.Requirements;
                if (requirements == null)
                    continue;

                for (int position = 0; position < requirements.Count; position++)
                {
                    Requirement? requirement = requirements[position];
                    if (requirement == null)
                        continue;

                    hash = fold(hash, requirement.TemplateId.HasValue ? requirement.TemplateId.Value.GetHashCode() : 0);
                    hash = fold(hash, requirement.Count ?? 0);
                    hash = fold(hash, requirement.Type == null ? 0 : requirement.Type.GetHashCode(StringComparison.Ordinal));
                }
            }

            return hash;
        }
        internal static string scavCaseName(RecipeRequirement payment)
        {
            return payment.Count > 1
                ? $"Scav case: {payment.Count.ToString("N0", CultureInfo.InvariantCulture)} {payment.Name}"
                : $"Scav case: {payment.Name}";
        }

        private bool isScavRecipe(string recipeId)
        {
            _ = GetRecipes();
            lock (recipeCacheLock)
                return cachedScavRecipeIds?.Contains(recipeId) == true;
        }
        private static readonly HashSet<MongoId> CurrencyTemplates =
        [
            new MongoId("5449016a4bdc2d6f028b456f"),
            new MongoId("5696686a4bdc2da3298b456a"),
            new MongoId("569668774bdc2da2298b4568"),
            new MongoId("5d235b4d86f7742e017bc88a")
        ];
        internal static int scavCaseCost(Requirement requirement, double discount)
        {
            int baseCount = requirementCount(requirement);
            if (discount <= 0
                || !requirement.TemplateId.HasValue
                || !CurrencyTemplates.Contains(requirement.TemplateId.Value))
                return baseCount;

            return Convert.ToInt32(Math.Max(baseCount * (1f - (float)discount), 1f));
        }

        private Func<Requirement, int> scavCaseCostFor(PmcData pmcData)
        {
            double discount = hasEliteSkill(pmcData, SkillTypes.Charisma)
                ? globalTable.Configuration?.SkillsSettings?.Charisma?.BonusSettings?.EliteBonusSettings?.ScavCaseDiscount ?? 0
                : 0;
            return requirement => scavCaseCost(requirement, discount);
        }
        private static bool hasEliteSkill(PmcData pmcData, SkillTypes skill)
        {
            CommonSkill? entry = pmcData.Skills?.Common?.FirstOrDefault(common => common?.Id == skill);
            return entry != null && entry.Progress >= CommonSkill.MaxSkillProgress;
        }

        public Dictionary<string, List<RecipeInfo>> GetRecipes()
        {
            lock (recipeCacheLock)
            {
                long nowMs = Environment.TickCount64;
                if (cachedRecipes != null
                    && recipeFingerprintCheckedAtMs >= 0
                    && nowMs - recipeFingerprintCheckedAtMs < RecipeFingerprintIntervalMs)
                    return cachedRecipes;

                List<HideoutProduction>? recipes = stableSnapshot(hideoutTable.Production.Recipes);
                List<ScavRecipe>? scavRecipes = stableSnapshot(hideoutTable.Production.ScavRecipes);
                long fingerprint = unchecked(recipeFingerprint(recipes) * 31 + scavRecipeFingerprint(scavRecipes));
                recipeFingerprintCheckedAtMs = nowMs;
                if (cachedRecipes != null && cachedRecipeFingerprint == fingerprint)
                    return cachedRecipes;

                var result = new Dictionary<string, List<RecipeInfo>>(StringComparer.Ordinal);
                var lookup = new Dictionary<string, RecipeInfo>(StringComparer.Ordinal);
                var productionLookup = new Dictionary<string, HideoutProduction>(StringComparer.Ordinal);
                var requirementSources = new Dictionary<string, List<Requirement>>(StringComparer.Ordinal);
                var scavRecipeIds = new HashSet<string>(StringComparer.Ordinal);

                if (recipes != null)
                {
                    Dictionary<MongoId, TemplateItem> items = templateTable.Items;
                    var itemNames = new Dictionary<MongoId, string>();
                    var itemPrices = new Dictionary<MongoId, int>();
                    int getPrice(MongoId templateId)
                    {
                        if (!itemPrices.TryGetValue(templateId, out int price))
                        {
                            try
                            {
                                price = (int)Math.Round(ragfairPriceService.GetFleaPriceForItem(templateId));
                            }
                            catch
                            {
                                price = 0;
                            }
                            itemPrices[templateId] = price;
                        }
                        return price;
                    }

                    string getItemName(MongoId templateId)
                    {
                        if (!itemNames.TryGetValue(templateId, out string? name))
                        {
                            name = itemHelper.GetItemName(templateId);
                            itemNames[templateId] = name;
                        }
                        return name;
                    }

                    foreach (HideoutProduction recipe in recipes)
                    {
                        if (recipe.Continuous == true || recipe.EndProduct == default || recipe.Id == default || !hasAreaType(recipe.AreaType))
                            continue;

                        var requirements = new List<RecipeRequirement>();
                        var sources = new List<Requirement>();
                        List<Requirement>? recipeRequirements = stableSnapshot(recipe.Requirements);
                        if (recipeRequirements != null)
                        {
                            foreach (Requirement requirement in recipeRequirements)
                            {
                                if ((requirement.Type != "Item" && requirement.Type != "Tool") || !requirement.TemplateId.HasValue)
                                    continue;

                                requirements.Add(new RecipeRequirement
                                {
                                    TemplateId = requirement.TemplateId.Value.ToString(),
                                    Name = getItemName(requirement.TemplateId.Value),
                                    Count = Math.Max(1, requirement.Count ?? 1),
                                    IsTool = requirement.Type == "Tool"
                                });
                                sources.Add(requirement);
                            }
                        }
                        if (requirements.Count == 0)
                            continue;

                        string category = resolveCategory(recipe.EndProduct, items);
                        if (!result.TryGetValue(category, out List<RecipeInfo>? categoryRecipes))
                        {
                            categoryRecipes = [];
                            result[category] = categoryRecipes;
                        }

                        int productCount = Math.Max(1, orDefault(recipe.Count, 1));
                        int productionTime = (int)orZero(recipe.ProductionTime);
                        var info = new RecipeInfo
                        {
                            RecipeId = recipe.Id.ToString(),
                            EndProduct = recipe.EndProduct.ToString(),
                            ProductName = getItemName(recipe.EndProduct),
                            AreaType = areaTypeOr(recipe.AreaType, -1),
                            ProductionTime = productionTime,
                            Requirements = requirements,
                            ProductCount = productCount
                        };
                        applyEconomics(info, recipe.EndProduct, getPrice);
                        categoryRecipes.Add(info);
                        lookup[info.RecipeId] = info;
                        productionLookup[info.RecipeId] = recipe;
                        requirementSources[info.RecipeId] = sources;
                    }
                    foreach (ScavRecipe scav in scavRecipes ?? [])
                    {
                        if (scav == null || scav.Id == default)
                            continue;

                        var requirements = new List<RecipeRequirement>();
                        var sources = new List<Requirement>();
                        foreach (Requirement requirement in stableSnapshot(scav.Requirements) ?? [])
                        {
                            if ((requirement.Type != "Item" && requirement.Type != "Tool") || !requirement.TemplateId.HasValue)
                                continue;

                            requirements.Add(new RecipeRequirement
                            {
                                TemplateId = requirement.TemplateId.Value.ToString(),
                                Name = getItemName(requirement.TemplateId.Value),
                                Count = Math.Max(1, requirement.Count ?? 1),
                                IsTool = requirement.Type == "Tool"
                            });
                            sources.Add(requirement);
                        }
                        if (requirements.Count == 0)
                            continue;

                        RecipeRequirement payment = requirements.FirstOrDefault(requirement => !requirement.IsTool) ?? requirements[0];
                        long cost = 0;
                        foreach (RecipeRequirement requirement in requirements.Where(requirement => !requirement.IsTool))
                            cost += (long)getPrice(new MongoId(requirement.TemplateId)) * requirement.Count;

                        var info = new RecipeInfo
                        {
                            RecipeId = scav.Id.ToString(),
                            EndProduct = payment.TemplateId,
                            ProductName = scavCaseName(payment),
                            AreaType = (int)HideoutAreas.ScavCase,
                            ProductionTime = (int)orZero(scav.ProductionTime),
                            Requirements = requirements,
                            ProductCount = 1,
                            IsScavCase = true,
                            MaterialCost = clampToInt(cost)
                        };

                        if (!result.TryGetValue(ScavCaseCategory, out List<RecipeInfo>? scavList))
                        {
                            scavList = [];
                            result[ScavCaseCategory] = scavList;
                        }
                        scavList.Add(info);
                        lookup[info.RecipeId] = info;
                        productionLookup[info.RecipeId] = new HideoutProduction
                        {
                            Id = scav.Id,
                            AreaType = HideoutAreas.ScavCase,
                            ProductionTime = scav.ProductionTime,
                            Requirements = scav.Requirements,
                            Continuous = false,
                            IsEncoded = false,
                            Locked = false,
                            Count = 1,
                            ProductionLimitCount = 0,
                            IsCodeProduction = false,
                            NeedFuelForAllProductionTime = false
                        };
                        requirementSources[info.RecipeId] = sources;
                        scavRecipeIds.Add(info.RecipeId);
                    }
                }

                foreach (List<RecipeInfo> list in result.Values)
                    list.Sort((left, right) => string.Compare(left.ProductName, right.ProductName, StringComparison.OrdinalIgnoreCase));

                cachedRecipeLookup = lookup;
                cachedProductionLookup = productionLookup;
                cachedRequirementSources = requirementSources;
                cachedScavRecipeIds = scavRecipeIds;
                cachedRecipes = result;
                cachedRecipeFingerprint = fingerprint;
                return result;
            }
        }

        public RecipeInfo? GetRecipeById(string recipeId)
        {
            _ = GetRecipes();
            lock (recipeCacheLock)
                return cachedRecipeLookup != null && cachedRecipeLookup.TryGetValue(recipeId, out RecipeInfo? recipe) ? recipe : null;
        }

        private QueueOperationResult enqueueDuringRaid(
            MongoId sessionId,
            SessionRuntime runtime,
            string recipeId,
            long now)
        {
            if (runtime.Telemetry?.RecipeListKnown != true)
                return QueueOperationResult.Fail("The recipe list for this profile was not loaded before the raid.");
            if (!runtime.Telemetry.AvailableRecipeIds.Contains(recipeId))
                return QueueOperationResult.Fail("This recipe is not available for the selected profile.");

            CraftQueueData data = craftQueueStore.Get(sessionId);
            if (countQueueEntries(data) >= MaximumQueueEntries)
                return QueueOperationResult.Fail($"The queue limit of {MaximumQueueEntries} entries has been reached.");

            RecipeInfo recipe = GetRecipeById(recipeId)!;
            PmcData pmcData;
            try
            {
                pmcData = getPmcData(sessionId);
            }
            catch (Exception ex)
            {
                return QueueOperationResult.Fail("The selected profile is unavailable: " + ex.Message);
            }

            if (!stationReadyFor(sessionId, recipeId))
                return QueueOperationResult.Fail(StationNotReadyError);
            if (!tryValidateProjectedRequirements(pmcData, data, recipeId, out string? error))
                return QueueOperationResult.Fail(error ?? "The required items are not available.");

            var command = new ClientCommand
            {
                Kind = ClientCommandKind.Enqueue,
                RecipeId = recipeId,
                CreatedAt = now,
                ExpiresAt = now + 120,
                NextDeliveryAt = now
            };
            runtime.Commands[command.CommandId] = command;

            if (!appendQueueEntry(data, recipe, command.CommandId, now, out int queueCount))
            {
                completeCommand(command, false, "The craft is already represented in the queue.", now);
                return QueueOperationResult.Fail(command.Error ?? "The craft is already represented in the queue.");
            }

            completeCommand(command, true, null, now);
            craftQueueStore.Set(sessionId);
            logger.LogInformation(
                "[CraftQueue] Enqueued {RecipeId} in area {Area} during a raid (queue size: {Count}).",
                recipeId,
                (HideoutAreas)recipe.AreaType,
                queueCount);
            return QueueOperationResult.Ok(command.CommandId, handledByServer: true);
        }

        private bool completePendingCommandsForRaid(
            MongoId sessionId,
            SessionRuntime runtime,
            CraftQueueData data,
            long now)
        {
            ClientCommand[] pendingCommands = runtime.Commands.Values
                .Where(command => command.Status != ClientCommandStatus.Completed)
                .OrderBy(command => command.CreatedAt)
                .ToArray();
            if (pendingCommands.Length == 0)
                return false;

            PmcData pmcData;
            try
            {
                pmcData = getPmcData(sessionId);
            }
            catch (Exception ex)
            {
                foreach (ClientCommand command in pendingCommands)
                    completeCommand(command, false, "The profile was unavailable during the raid handover: " + ex.Message, now);
                return false;
            }

            bool queueChanged = false;
            foreach (ClientCommand command in pendingCommands)
            {
                if (command.Kind != ClientCommandKind.Enqueue)
                {
                    completeCommand(command, false, "An active craft cannot be aborted safely while EFT is in a raid.", now);
                    continue;
                }

                RecipeInfo? recipe = GetRecipeById(command.RecipeId);
                if (recipe == null)
                {
                    completeCommand(command, false, "Recipe metadata is no longer available.", now);
                    continue;
                }
                if (countQueueEntries(data) >= MaximumQueueEntries)
                {
                    completeCommand(command, false, $"The queue limit of {MaximumQueueEntries} entries has been reached.", now);
                    continue;
                }
                if (!tryValidateProjectedRequirements(pmcData, data, command.RecipeId, out string? error))
                {
                    completeCommand(command, false, error ?? "The required items are not available.", now);
                    continue;
                }

                if (appendQueueEntry(data, recipe, command.CommandId, now, out int queueCount))
                {
                    queueChanged = true;
                    logger.LogInformation(
                        "[CraftQueue] Enqueued {RecipeId} in area {Area} during the raid handover (queue size: {Count}).",
                        command.RecipeId,
                        (HideoutAreas)recipe.AreaType,
                        queueCount);
                }
                completeCommand(command, true, null, now);
            }

            return queueChanged;
        }

        private bool reconcileRaidHandover(
            MongoId sessionId,
            SessionRuntime runtime,
            CraftQueueData data,
            PmcData pmcData,
            long now)
        {
            Dictionary<string, long> activeKeys = getActiveProductionKeys(pmcData);
            var confirmed = new List<(HideoutAreas Area, LinkedList<QueuedProductionRequest> Queue, QueuedProductionRequest Entry)>();
            var reset = new List<QueuedProductionRequest>();

            foreach ((HideoutAreas area, LinkedList<QueuedProductionRequest> queue) in data.AreaQueues)
            {
                foreach (QueuedProductionRequest entry in queue)
                {
                    if (entry.Status is not (QueueEntryStatus.Claimed or QueueEntryStatus.Starting))
                        continue;

                    if (activeKeys.ContainsKey(productionKey(area, entry.RecipeId)))
                        confirmed.Add((area, queue, entry));
                    else
                        reset.Add(entry);
                }
            }

            foreach ((HideoutAreas area, LinkedList<QueuedProductionRequest> queue, QueuedProductionRequest entry) in confirmed)
            {
                queue.Remove(entry);
                activeKeys.TryGetValue(productionKey(area, entry.RecipeId), out long startedAt);
                Production? started = null;
                pmcData.Hideout?.Production?.TryGetValue(new MongoId(entry.RecipeId), out started);
                addStartLedger(
                    data,
                    runtime,
                    entry,
                    (int)area,
                    startedAt,
                    raidStart: true,
                    productionSeconds: started?.ProductionTime ?? 0);
                runtime.RecentlyConfirmedQueueIds[entry.QueueId] = now + CommandRetentionSeconds;
                logger.LogInformation(
                    "[CraftQueue] Reconciled production {RecipeId} during the raid handover and removed queue entry {QueueId}.",
                    entry.RecipeId,
                    entry.QueueId);
            }
            if (confirmed.Count > 0)
                requestProfileSave(sessionId, runtime);

            foreach (QueuedProductionRequest entry in reset)
            {
                entry.Status = QueueEntryStatus.Queued;
                entry.LeaseUntil = null;
                entry.RetryAt = null;
                entry.LastError = null;
                entry.AwaitingMaterials = false;
                entry.UpdatedAt = now;
            }

            return confirmed.Count > 0 || reset.Count > 0;
        }

        private bool collectCompletedProductions(
            MongoId sessionId,
            SessionRuntime runtime,
            CraftQueueData data,
            PmcData pmcData,
            long now)
        {
            bool changed = false;
            bool ledgerChanged = false;
            Dictionary<MongoId, Production> productions = pmcData.Hideout!.Production!;
            foreach ((MongoId productionId, Production? production) in productions.ToArray())
            {
                if (production == null)
                    continue;

                HideoutProduction? recipe = getProductionRecipe(productionId.ToString());
                if (recipe == null || recipe.Continuous == true)
                    continue;

                if (production.InProgress != true)
                {
                    if (production.SptIsComplete == true)
                    {
                        productions.Remove(productionId);
                        ledgerChanged |= settleCollectedRaidStarts(data, productionId.ToString(), production.StartTimestamp ?? 0);
                        changed = true;
                    }
                    continue;
                }

                double progress = production.Progress ?? 0;
                double productionTime = production.ProductionTime ?? 0;
                if (progress < productionTime)
                    continue;

                string retryKey = productionId.ToString();
                if (runtime.ProductionRetryAt.TryGetValue(retryKey, out long retryAt) && retryAt > now)
                    continue;

                try
                {
                    _ = hideoutController.TakeProduction(
                        pmcData,
                        new HideoutTakeProductionRequestData
                        {
                            Action = "HideoutTakeProduction",
                            RecipeId = recipe.Id,
                            Timestamp = checked((int)Math.Min(int.MaxValue, now))
                        },
                        sessionId);

                    bool collected = !productions.TryGetValue(productionId, out Production? current)
                        || (current?.InProgress != true && current?.SptIsComplete == true);
                    if (!collected)
                    {
                        runtime.ProductionRetryAt[retryKey] = now + CollectRetrySeconds;
                        continue;
                    }

                    productions.Remove(productionId);
                    runtime.ProductionRetryAt.Remove(retryKey);
                    ledgerChanged |= settleCollectedRaidStarts(data, productionId.ToString(), production.StartTimestamp ?? 0);
                    ledgerChanged |= releaseMaterialWaits(data, now) > 0;
                    changed = true;
                    logger.LogInformation(
                        "[CraftQueue] Collected completed production {RecipeId} on the server during a raid.",
                        recipe.Id);
                }
                catch (Exception ex)
                {
                    runtime.ProductionRetryAt[retryKey] = now + CollectRetrySeconds;
                    logger.LogWarning(
                        ex,
                        "[CraftQueue] Collecting completed production {RecipeId} during a raid will retry later.",
                        recipe.Id);
                }
            }

            if (ledgerChanged)
                craftQueueStore.Set(sessionId);
            return changed;
        }
        internal static bool settleCollectedRaidStarts(CraftQueueData data, string recipeId, long startTimestamp)
        {
            return data.PendingStartConfirmations.RemoveAll(record => record.RaidStart
                && string.Equals(record.RecipeId, recipeId, StringComparison.Ordinal)
                && (startTimestamp <= 0 || record.StartTimestamp <= startTimestamp)) > 0;
        }

        private bool startQueuedProductions(
            MongoId sessionId,
            SessionRuntime runtime,
            CraftQueueData data,
            PmcData pmcData,
            long now)
        {
            bool changed = false;
            Dictionary<HideoutAreas, int> occupiedByArea = countOccupiedSlots(pmcData);
            HashSet<string> busyRecipes = getProfileBusyRecipes(pmcData);
            int capacity = profileProductionCapacity(pmcData);
            bool generatorOn = pmcData.Hideout?.Areas?
                .FirstOrDefault(area => area.Type == HideoutAreas.Generator)?.Active == true;
            HashSet<HideoutAreas> needPower = getStationsNeedingPower();
            ServerInventorySnapshot? stash = null;
            bool toolsFree(QueuedProductionRequest candidate) => checkToolsWithBackoff(
                runtime.ToolWaitUntil,
                candidate,
                now,
                () => hasToolsInStash(() => stash ??= createInventorySnapshot(pmcData), candidate.RecipeId));

            foreach ((HideoutAreas area, LinkedList<QueuedProductionRequest> queue) in data.AreaQueues.OrderBy(pair => (int)pair.Key))
            {
                for (int pass = 0; pass < capacity; pass++)
                {
                    occupiedByArea.TryGetValue(area, out int occupied);
                    QueuedProductionRequest? entry = pickNextForStation(queue, capacity, occupied, busyRecipes, now, toolsFree);
                    if (entry == null)
                        break;

                    HideoutProduction? recipe = getProductionRecipe(entry.RecipeId);
                    if (recipe == null || recipe.AreaType != area)
                    {
                        entry.Status = QueueEntryStatus.NeedsReview;
                        entry.LeaseUntil = null;
                        entry.RetryAt = null;
                        entry.LastError = recipe == null
                            ? "Recipe metadata is no longer available."
                            : "The saved queue area no longer matches the recipe.";
                        entry.UpdatedAt = now;
                        craftQueueStore.Set(sessionId);
                        changed = true;
                        break;
                    }
                    string? notReady = stationLevelBlock(pmcData.Hideout?.Areas, area, requiredStationLevel(recipe));
                    if (notReady != null)
                    {
                        if (noteWaiting(entry, notReady, now))
                        {
                            craftQueueStore.Set(sessionId);
                            changed = true;
                        }
                        break;
                    }
                    if (!generatorOn && needPower.Contains(area))
                    {
                        if (noteWaiting(entry, StationPowerMessage, now))
                        {
                            craftQueueStore.Set(sessionId);
                            changed = true;
                        }
                        break;
                    }

                    if (recipe.NeedFuelForAllProductionTime == true && !generatorOn)
                    {
                        deferRaidEntry(entry, now, "The generator must be running before this craft can start.");
                        craftQueueStore.Set(sessionId);
                        changed = true;
                        break;
                    }

                    bool scavCase = isScavRecipe(entry.RecipeId);
                    if (!trySelectServerRequirements(
                            pmcData,
                            recipe,
                            out List<IdWithCount> items,
                            out List<IdWithCount> tools,
                            out string? error,
                            scavCase ? scavCaseCostFor(pmcData) : null))
                    {
                        deferRaidEntry(entry, now, error ?? "The required items are not currently available.", awaitingMaterials: true);
                        craftQueueStore.Set(sessionId);
                        changed = true;
                        break;
                    }
                    entry.Status = QueueEntryStatus.Starting;
                    entry.LeaseUntil = now + StartConfirmationSeconds;
                    entry.RetryAt = null;
                    entry.LastError = null;
                    entry.AwaitingMaterials = false;
                    entry.AttemptCount++;
                    entry.UpdatedAt = now;
                    craftQueueStore.Set(sessionId);
                    changed = true;

                    Exception? startError = null;
                    try
                    {
                        if (scavCase)
                        {
                            _ = hideoutController.ScavCaseProductionStart(
                                pmcData,
                                new HideoutScavCaseStartRequestData
                                {
                                    Action = "HideoutScavCaseProductionStart",
                                    RecipeId = recipe.Id,
                                    Items = items,
                                    Tools = tools,
                                    Timestamp = now
                                },
                                sessionId);
                        }
                        else
                        {
                            _ = hideoutController.SingleProductionStart(
                                pmcData,
                                new HideoutSingleProductionStartRequestData
                                {
                                    Action = "HideoutSingleProductionStart",
                                    RecipeId = recipe.Id,
                                    Items = items,
                                    Tools = tools,
                                    Timestamp = now
                                },
                                sessionId);
                        }
                    }
                    catch (Exception ex)
                    {
                        startError = ex;
                    }

                    Production? startedProduction = null;
                    bool started = pmcData.Hideout?.Production?.TryGetValue(recipe.Id, out startedProduction) == true
                        && startedProduction?.InProgress == true;
                    if (started)
                    {
                        queue.Remove(entry);
                        addStartLedger(
                            data,
                            runtime,
                            entry,
                            (int)area,
                            startedProduction?.StartTimestamp ?? 0,
                            raidStart: true,
                            productionSeconds: startedProduction?.ProductionTime ?? 0);
                        runtime.RecentlyConfirmedQueueIds[entry.QueueId] = now + CommandRetentionSeconds;
                        craftQueueStore.Set(sessionId);
                        requestProfileSave(sessionId, runtime);
                        occupiedByArea[area] = occupied + 1;
                        busyRecipes.Add(recipe.Id.ToString());
                        stash = null;
                        logger.LogInformation(
                            "[CraftQueue] Started queued production {RecipeId} in area {Area} on the server during a raid.",
                            recipe.Id,
                            area);
                        if (startError != null)
                        {
                            logger.LogWarning(
                                startError,
                                "[CraftQueue] Production {RecipeId} was registered despite an exception while starting it.",
                                recipe.Id);
                        }
                        continue;
                    }

                    deferRaidEntry(
                        entry,
                        now,
                        startError == null
                            ? "SPT did not register the production; CraftQueue will retry it."
                            : "SPT rejected the production: " + startError.Message,
                        incrementAttempt: false);
                    craftQueueStore.Set(sessionId);
                    if (startError != null)
                    {
                        logger.LogWarning(
                            startError,
                            "[CraftQueue] Starting queued production {RecipeId} during a raid will retry later.",
                            recipe.Id);
                    }
                    break;
                }
            }

            return changed;
        }

        private static void deferRaidEntry(
            QueuedProductionRequest entry,
            long now,
            string error,
            bool incrementAttempt = true,
            bool awaitingMaterials = false)
        {
            if (incrementAttempt)
                entry.AttemptCount++;
            entry.AwaitingMaterials = awaitingMaterials;
            entry.Status = QueueEntryStatus.Queued;
            entry.LeaseUntil = null;
            entry.RetryAt = now + retryDelaySeconds(entry.AttemptCount);
            entry.LastError = sanitizeError(error);
            entry.UpdatedAt = now;
        }

        private List<ActiveProductionView> createServerActiveProductionView(MongoId sessionId, long now)
        {
            PmcData pmcData;
            try
            {
                pmcData = getPmcData(sessionId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[CraftQueue] Profile {ProfileId} is unavailable; active crafts cannot be shown.", sessionId);
                return [];
            }

            if (pmcData.Hideout?.Production == null)
                return [];

            var result = new List<ActiveProductionView>();
            foreach ((MongoId productionId, Production? production) in pmcData.Hideout.Production.ToArray())
            {
                if (production?.InProgress != true)
                    continue;

                RecipeInfo? recipe = GetRecipeById(productionId.ToString());
                if (recipe == null)
                    continue;

                double rate = progressRate(pmcData, productionId.ToString(), production);
                double total = Math.Max(0, production.ProductionTime ?? 0);
                double progress = Math.Max(0, production.Progress ?? 0) + pendingProgress(pmcData, rate, now);
                double remainingCraftSeconds = Math.Max(0, total - progress);
                result.Add(new ActiveProductionView
                {
                    RecipeId = productionId.ToString(),
                    ProductName = recipe.ProductName,
                    AreaType = recipe.AreaType,
                    TimeLeft = rate > 0 ? toSafeInt(remainingCraftSeconds / rate) : toSafeInt(remainingCraftSeconds),
                    ProductionTime = toSafeInt(total),
                    ProgressRate = rate,
                    Slowed = slowedByPowerFromRate(rate, recipe.IsScavCase),
                    InstanceId = productionId + ":" + (production.StartTimestamp ?? 0)
                });
            }

            return result.OrderBy(production => production.AreaType).ToList();
        }
        private double progressRate(PmcData pmcData, string recipeId, Production production)
        {
            if (production.Interrupted == true)
                return 0;

            HideoutProduction? recipe = getProductionRecipe(recipeId);
            if (recipe?.AreaType is not HideoutAreas areaType)
                return 1;

            bool generatorOn = pmcData.Hideout?.Areas?
                .FirstOrDefault(area => area.Type == HideoutAreas.Generator)?.Active == true;
            if (generatorOn)
                return 1;
            if (production.NeedFuelForAllProductionTime ?? isTrue(recipe.NeedFuelForAllProductionTime))
                return 0;
            bool needsFuel = hideoutTable.Areas?
                .FirstOrDefault(area => area.Type == areaType)?.NeedsFuel == true;
            return needsFuel ? hideoutTable.Settings?.GeneratorSpeedWithoutFuel ?? 0 : 1;
        }
        internal static bool slowedByPowerFromRate(double rate, bool isScavCase)
        {
            return !isScavCase && rate > 0 && rate < 1;
        }
        internal static bool slowedByPowerFromTelemetry(
            double reportedRate,
            bool isScavCase,
            bool stationNeedsPower,
            AreaSlotTelemetry? slot)
        {
            return !isScavCase
                && reportedRate > 0
                && stationNeedsPower
                && slot is { CanStart: false };
        }
        private double pendingProgress(PmcData pmcData, double rate, long now)
        {
            long lastTick = pmcData.Hideout?.SptUpdateLastRunTimestamp ?? 0;
            if (rate <= 0 || lastTick <= 0 || now <= lastTick)
                return 0;
            return (now - lastTick) * rate;
        }

        private PmcData getPmcData(MongoId sessionId)
        {
            return saveServer.GetProfile(sessionId).CharacterData?.PmcData
                ?? throw new InvalidOperationException("The PMC profile is unavailable.");
        }

        private HideoutProduction? getProductionRecipe(string recipeId)
        {
            _ = GetRecipes();
            lock (recipeCacheLock)
            {
                return cachedProductionLookup != null
                    && cachedProductionLookup.TryGetValue(recipeId, out HideoutProduction? recipe)
                        ? recipe
                        : null;
            }
        }
        private Dictionary<HideoutAreas, int> countOccupiedSlots(PmcData pmcData)
        {
            var result = new Dictionary<HideoutAreas, int>();
            foreach ((MongoId productionId, Production? production) in pmcData.Hideout?.Production ?? [])
            {
                HideoutProduction? recipe = getProductionRecipe(productionId.ToString());
                if (production?.InProgress == true && recipe?.AreaType is HideoutAreas area)
                    result[area] = result.GetValueOrDefault(area) + 1;
            }
            return result;
        }
        private static HashSet<string> getProfileBusyRecipes(PmcData pmcData)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach ((MongoId productionId, Production? production) in pmcData.Hideout?.Production ?? [])
            {
                if (production?.InProgress == true)
                    result.Add(productionId.ToString());
            }
            return result;
        }
        private Dictionary<string, long> getActiveProductionKeys(PmcData pmcData)
        {
            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach ((MongoId productionId, Production? production) in pmcData.Hideout?.Production ?? [])
            {
                HideoutProduction? recipe = getProductionRecipe(productionId.ToString());
                if (production?.InProgress == true && recipe?.AreaType is HideoutAreas area)
                    result[productionKey(area, productionId.ToString())] = production.StartTimestamp ?? 0;
            }
            return result;
        }

        private static string productionKey(HideoutAreas area, string recipeId)
        {
            return ((int)area).ToString() + ":" + recipeId;
        }

        private static int toSafeInt(double value)
        {
            return checked((int)Math.Min(int.MaxValue, Math.Ceiling(Math.Max(0, value))));
        }

        private static LinkedList<QueuedProductionRequest> getOrCreateQueue(CraftQueueData data, HideoutAreas area)
        {
            if (!data.AreaQueues.TryGetValue(area, out LinkedList<QueuedProductionRequest>? queue))
            {
                queue = [];
                data.AreaQueues[area] = queue;
            }
            return queue;
        }

        private static bool appendQueueEntry(
            CraftQueueData data,
            RecipeInfo recipe,
            string sourceCommandId,
            long now,
            out int queueCount)
        {
            HideoutAreas area = (HideoutAreas)recipe.AreaType;
            LinkedList<QueuedProductionRequest> queue = getOrCreateQueue(data, area);

            if (data.AreaQueues.Values
                .SelectMany(existingQueue => existingQueue)
                .Any(entry => entry.SourceCommandId == sourceCommandId))
            {
                queueCount = queue.Count;
                return false;
            }

            queue.AddLast(new QueuedProductionRequest
            {
                RecipeId = recipe.RecipeId,
                SourceCommandId = sourceCommandId,
                CreatedAt = now,
                UpdatedAt = now
            });
            queueCount = queue.Count;
            return true;
        }

        private bool tryValidateProjectedRequirements(
            PmcData pmcData,
            CraftQueueData data,
            string candidateRecipeId,
            out string? error)
        {
            error = null;
            HideoutProduction? candidateRecipe = getProductionRecipe(candidateRecipeId);
            if (candidateRecipe?.AreaType is not HideoutAreas candidateArea)
            {
                error = "Recipe metadata is no longer available.";
                return false;
            }

            ServerInventorySnapshot snapshot = createInventorySnapshot(pmcData);
            List<ServerCraftPlan> activePlans = getActivePlans(pmcData);
            HashSet<string> activeKeys = activePlans
                .Select(plan => productionKey(plan.Area, plan.Recipe.Id.ToString()))
                .ToHashSet(StringComparer.Ordinal);

            var queuedPlans = new List<ServerCraftPlan>();
            foreach ((HideoutAreas area, LinkedList<QueuedProductionRequest> queue) in data.AreaQueues)
            {
                foreach (QueuedProductionRequest entry in queue)
                {
                    if (entry.Status == QueueEntryStatus.NeedsReview)
                        continue;
                    if (entry.Status is QueueEntryStatus.Claimed or QueueEntryStatus.Starting
                        && activeKeys.Contains(productionKey(area, entry.RecipeId)))
                        continue;

                    HideoutProduction? queuedRecipe = getProductionRecipe(entry.RecipeId);
                    if (queuedRecipe != null)
                        queuedPlans.Add(new ServerCraftPlan(area, queuedRecipe));
                }
            }
            queuedPlans.Add(new ServerCraftPlan(candidateArea, candidateRecipe));
            Func<Requirement, int> scavCost = scavCaseCostFor(pmcData);
            List<(Requirement Requirement, int Required)> consumableRequirements = queuedPlans
                .SelectMany(plan =>
                {
                    bool scavCase = isScavRecipe(plan.Recipe.Id.ToString());
                    return (plan.Recipe.Requirements ?? [])
                        .Select(requirement => (Requirement: requirement, Required: scavCase ? scavCost(requirement) : requirementCount(requirement)));
                })
                .Where(pair => pair.Requirement.Type == "Item" && pair.Requirement.TemplateId.HasValue)
                .OrderBy(pair => countSuitableItems(snapshot, pair.Requirement))
                .ToList();
            var remainingByItem = snapshot.StashItems.ToDictionary(
                item => item.Id,
                stackCount,
                EqualityComparer<MongoId>.Default);

            foreach ((Requirement requirement, int required) in consumableRequirements)
            {
                int remaining = required;
                int available = 0;
                foreach (Item item in getSuitableItems(snapshot, requirement))
                {
                    if (!remainingByItem.TryGetValue(item.Id, out int itemRemaining) || itemRemaining <= 0)
                        continue;

                    available += itemRemaining;
                    int take = Math.Min(remaining, itemRemaining);
                    remainingByItem[item.Id] = itemRemaining - take;
                    remaining -= take;
                    if (remaining <= 0)
                        break;
                }

                if (remaining > 0)
                {
                    error = "Not enough " + requirementName(requirement) + ": available " + available
                        + ", required " + required + " including queued crafts.";
                    return false;
                }
            }

            var allPlans = new List<ServerCraftPlan>(activePlans.Count + queuedPlans.Count);
            allPlans.AddRange(activePlans);
            allPlans.AddRange(queuedPlans);
            return validateProjectedTools(pmcData, snapshot, allPlans, out error);
        }
        private static Dictionary<MongoId, int> getToolsHeldByRunningCrafts(PmcData pmcData)
        {
            return (pmcData.Hideout?.Production ?? [])
                .Where(pair => pair.Value?.InProgress == true)
                .SelectMany(pair => pair.Value?.SptRequiredTools ?? [])
                .GroupBy(item => item.Template)
                .ToDictionary(group => group.Key, group => group.Sum(stackCount));
        }

        private bool validateProjectedTools(
            PmcData pmcData,
            ServerInventorySnapshot snapshot,
            IReadOnlyCollection<ServerCraftPlan> plans,
            out string? error)
        {
            error = null;
            var requirementsByTemplate = plans
                .SelectMany(plan => plan.Recipe.Requirements ?? [])
                .Where(requirement => requirement.Type == "Tool" && requirement.TemplateId.HasValue)
                .GroupBy(requirement => requirement.TemplateId!.Value)
                .ToDictionary(group => group.Key, group => group.ToList());

            var requiredByArea = new Dictionary<HideoutAreas, Dictionary<MongoId, int>>();
            foreach (ServerCraftPlan plan in plans)
            {
                if (!requiredByArea.TryGetValue(plan.Area, out Dictionary<MongoId, int>? areaRequirements))
                {
                    areaRequirements = [];
                    requiredByArea[plan.Area] = areaRequirements;
                }

                foreach (IGrouping<MongoId, Requirement> group in (plan.Recipe.Requirements ?? [])
                    .Where(requirement => requirement.Type == "Tool" && requirement.TemplateId.HasValue)
                    .GroupBy(requirement => requirement.TemplateId!.Value))
                {
                    int count = group.Sum(requirementCount);
                    areaRequirements.TryGetValue(group.Key, out int existing);
                    areaRequirements[group.Key] = Math.Max(existing, count);
                }
            }

            Dictionary<MongoId, int> heldTools = getToolsHeldByRunningCrafts(pmcData);

            foreach ((MongoId templateId, List<Requirement> requirements) in requirementsByTemplate)
            {
                int required = requiredByArea.Values.Sum(area =>
                    area.TryGetValue(templateId, out int count) ? count : 0);
                int available = snapshot.GetItems(templateId)
                    .Where(item => requirements.Any(requirement => isSuitableItem(snapshot, requirement, item)))
                    .Sum(stackCount);
                if (heldTools.TryGetValue(templateId, out int held))
                    available += held;

                if (available < required)
                {
                    error = "Missing tool " + requirementName(requirements[0]) + ": available " + available
                        + ", required " + required + " across queued areas.";
                    return false;
                }
            }

            return true;
        }

        private bool trySelectServerRequirements(
            PmcData pmcData,
            HideoutProduction recipe,
            out List<IdWithCount> items,
            out List<IdWithCount> tools,
            out string? error,
            Func<Requirement, int>? costOf = null)
        {
            items = [];
            tools = [];
            error = null;

            ServerInventorySnapshot snapshot = createInventorySnapshot(pmcData);
            var usedCounts = new Dictionary<MongoId, int>();
            var selectedItems = new Dictionary<MongoId, int>();
            var selectedTools = new Dictionary<MongoId, int>();

            foreach (Requirement requirement in recipe.Requirements ?? [])
            {
                if ((requirement.Type != "Item" && requirement.Type != "Tool") || !requirement.TemplateId.HasValue)
                    continue;

                int remaining = costOf?.Invoke(requirement) ?? requirementCount(requirement);
                foreach (Item item in itemsToSpend(snapshot, requirement))
                {
                    if (remaining <= 0)
                        break;

                    usedCounts.TryGetValue(item.Id, out int used);
                    int available = Math.Max(0, stackCount(item) - used);
                    int take = Math.Min(remaining, available);
                    if (take <= 0)
                        continue;

                    Dictionary<MongoId, int> destination = requirement.Type == "Tool" ? selectedTools : selectedItems;
                    destination.TryGetValue(item.Id, out int selected);
                    destination[item.Id] = selected + take;
                    usedCounts[item.Id] = used + take;
                    remaining -= take;
                }

                if (remaining > 0)
                {
                    error = "Not enough " + requirementName(requirement) + " to start this craft.";
                    return false;
                }
            }

            items = selectedItems.Select(pair => new IdWithCount { Id = pair.Key, Count = pair.Value }).ToList();
            tools = selectedTools.Select(pair => new IdWithCount { Id = pair.Key, Count = pair.Value }).ToList();
            return true;
        }

        private List<ServerCraftPlan> getActivePlans(PmcData pmcData)
        {
            var result = new List<ServerCraftPlan>();
            foreach ((MongoId productionId, Production? production) in pmcData.Hideout?.Production ?? [])
            {
                HideoutProduction? recipe = getProductionRecipe(productionId.ToString());
                if (production?.InProgress == true && recipe?.AreaType is HideoutAreas area)
                    result.Add(new ServerCraftPlan(area, recipe));
            }
            return result;
        }

        private ServerInventorySnapshot createInventorySnapshot(PmcData pmcData)
        {
            List<Item> allItems = pmcData.Inventory?.Items ?? [];
            string stashId = pmcData.Inventory?.Stash.ToString() ?? "";
            var itemsById = new Dictionary<string, Item>(StringComparer.Ordinal);
            foreach (Item item in allItems)
                itemsById[item.Id.ToString()] = item;

            var ancestryCache = new Dictionary<string, bool>(StringComparer.Ordinal);
            bool isInStash(Item candidate)
            {
                var path = new List<string>();
                var visited = new HashSet<string>(StringComparer.Ordinal);
                Item current = candidate;
                bool result;
                while (true)
                {
                    string currentId = current.Id.ToString();
                    if (ancestryCache.TryGetValue(currentId, out result))
                        break;
                    if (!visited.Add(currentId))
                    {
                        result = false;
                        break;
                    }

                    path.Add(currentId);
                    if (current.ParentId == stashId && current.SlotId == "hideout")
                    {
                        result = true;
                        break;
                    }
                    if (string.IsNullOrEmpty(current.ParentId)
                        || !itemsById.TryGetValue(current.ParentId, out Item? parent))
                    {
                        result = false;
                        break;
                    }
                    current = parent;
                }

                foreach (string itemId in path)
                    ancestryCache[itemId] = result;
                return result;
            }
            List<Item> stashItems = allItems.Where(isInStash).ToList();
            return new ServerInventorySnapshot(stashItems, allItems, templateTable.Items);
        }
        private IEnumerable<Item> itemsToSpend(ServerInventorySnapshot snapshot, Requirement requirement)
        {
            return getSuitableItems(snapshot, requirement).OrderBy(preferNonFoundInRaid);
        }

        private static int preferNonFoundInRaid(Item item)
        {
            return item.Upd?.SpawnedInSession == true ? 1 : 0;
        }

        private IEnumerable<Item> getSuitableItems(ServerInventorySnapshot snapshot, Requirement requirement)
        {
            if (!requirement.TemplateId.HasValue)
                return [];
            return snapshot.GetItems(requirement.TemplateId.Value)
                .Where(item => isSuitableItem(snapshot, requirement, item));
        }

        private int countSuitableItems(ServerInventorySnapshot snapshot, Requirement requirement)
        {
            return getSuitableItems(snapshot, requirement).Count();
        }

        private bool isSuitableItem(ServerInventorySnapshot snapshot, Requirement requirement, Item item)
        {
            if (!requirement.TemplateId.HasValue || item.Template != requirement.TemplateId.Value)
                return false;
            if (item.Upd?.PinLockState == PinLockState.Locked)
                return false;
            if (requirement.IsSpawnedInSession == true && item.Upd?.SpawnedInSession != true)
                return false;
            if (!snapshot.IsEmptyRequirementItem(item))
                return false;
            if (requirement.IsFunctional == true
                && itemHelper.IsOfBaseclass(item.Template, BaseClasses.WEAPON)
                && !snapshot.HasRequiredParts(item))
                return false;

            if (snapshot.TryGetTemplate(item.Template, out TemplateItem? template)
                && template?.Properties?.IsEncoded.HasValue == true)
            {
                bool actual = item.Upd?.RecodableComponent?.IsEncoded
                    ?? template.Properties.IsEncoded
                    ?? false;
                if (actual != (requirement.IsEncoded ?? false))
                    return false;
            }

            return true;
        }

        private string requirementName(Requirement requirement)
        {
            return requirement.TemplateId.HasValue
                ? itemHelper.GetItemName(requirement.TemplateId.Value)
                : "item";
        }

        private static int requirementCount(Requirement requirement)
        {
            return Math.Max(1, requirement.Count ?? 1);
        }

        private static int stackCount(Item item)
        {
            return Math.Max(1, checked((int)Math.Min(int.MaxValue, Math.Floor(item.Upd?.StackObjectsCount ?? 1))));
        }

        private QueueOperationResult addCommand(
            SessionRuntime runtime,
            ClientCommandKind kind,
            string recipeId,
            string? instanceId,
            long now,
            int ttlSeconds)
        {
            int pendingCount = runtime.Commands.Values.Count(command => command.Status != ClientCommandStatus.Completed);
            if (pendingCount >= MaximumPendingCommands)
                return QueueOperationResult.Fail($"Too many commands are still waiting for EFT (limit {MaximumPendingCommands}). Wait a moment and try again.");

            var command = new ClientCommand
            {
                Kind = kind,
                RecipeId = recipeId,
                InstanceId = instanceId,
                CreatedAt = now,
                ExpiresAt = now + ttlSeconds,
                NextDeliveryAt = now
            };
            runtime.Commands[command.CommandId] = command;
            return QueueOperationResult.Ok(command.CommandId);
        }

        private static void completeCommand(ClientCommand command, bool success, string? error, long now)
        {
            command.Status = ClientCommandStatus.Completed;
            command.Success = success;
            command.Error = error;
            command.CompletedAt = now;
        }

        private static string? sanitizeError(string? error)
        {
            if (string.IsNullOrWhiteSpace(error))
                return null;
            string normalized = error.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return normalized.Length <= 300 ? normalized : normalized[..300];
        }

        private static bool isEnvironmentalFailure(string? errorCode)
        {
            return errorCode is "area_busy" or "recipe_busy" or "generator_unavailable" or "executor_changed" or "station_not_built";
        }
        internal static bool isMaterialShortage(string? errorCode)
        {
            return errorCode is "requirements_unavailable";
        }
        internal static int releaseMaterialWaits(CraftQueueData data, long now)
        {
            int released = 0;
            foreach (LinkedList<QueuedProductionRequest> queue in data.AreaQueues.Values)
            {
                foreach (QueuedProductionRequest entry in queue)
                {
                    if (!entry.AwaitingMaterials
                        || entry.Status != QueueEntryStatus.Queued
                        || !(entry.RetryAt > now))
                        continue;

                    entry.RetryAt = null;
                    entry.AttemptCount = 0;
                    entry.UpdatedAt = now;
                    released++;
                }
            }

            return released;
        }

        private static int retryDelaySeconds(int attemptCount)
        {
            int exponent = Math.Clamp(attemptCount - 1, 0, 5);
            return Math.Min(300, 15 * (1 << exponent));
        }

        private static List<ActiveProductionTelemetry> sanitizeProductions(IEnumerable<ActiveProductionTelemetry>? productions)
        {
            return (productions ?? [])
                .Where(production => production != null
                    && !string.IsNullOrWhiteSpace(production.RecipeId)
                    && !string.IsNullOrWhiteSpace(production.InstanceId))
                .Take(MaximumTelemetryProductions)
                .Select(production => new ActiveProductionTelemetry
                {
                    RecipeId = production.RecipeId,
                    AreaType = production.AreaType,
                    TimeLeft = Math.Max(0, production.TimeLeft),
                    ProductionTime = Math.Max(0, production.ProductionTime),
                    ProgressRate = double.IsFinite(production.ProgressRate)
                        ? Math.Clamp(production.ProgressRate, 0, 1)
                        : 1,
                    InstanceId = production.InstanceId
                })
                .ToList();
        }

        private static List<ClientCommand> getCommandsForDelivery(SessionRuntime runtime, long now)
        {
            var result = new List<ClientCommand>();
            foreach (ClientCommand command in runtime.Commands.Values
                .Where(command => command.Status != ClientCommandStatus.Completed && command.NextDeliveryAt <= now)
                .OrderBy(command => command.CreatedAt))
            {
                command.Status = ClientCommandStatus.Delivered;
                command.NextDeliveryAt = now + 5;
                command.DeliveryCount++;
                result.Add(copyCommand(command));
            }

            return result;
        }

        private static ClientCommand copyCommand(ClientCommand command)
        {
            return command with { };
        }

        private QueueClaim? claimNext(
            MongoId sessionId,
            CraftQueueData data,
            SessionRuntime runtime,
            ClientTelemetrySnapshot telemetry,
            long now,
            out bool changed)
        {
            changed = false;
            Dictionary<int, int> runningByArea = telemetry.Productions
                .GroupBy(production => production.AreaType)
                .ToDictionary(group => group.Key, group => group.Count());
            var busyRecipes = new HashSet<string>(telemetry.Productions.Select(production => production.RecipeId), StringComparer.Ordinal);
            foreach (AreaSlotTelemetry slot in telemetry.AreaSlots.Values)
                busyRecipes.UnionWith(slot.CompletedRecipeIds);
            ServerInventorySnapshot? stash = null;
            bool toolsFree(QueuedProductionRequest candidate) => checkToolsWithBackoff(
                runtime.ToolWaitUntil,
                candidate,
                now,
                () => hasToolsInStash(() => stash ??= createInventorySnapshot(getPmcData(sessionId)), candidate.RecipeId));
            List<BotHideoutArea>? stations = null;
            bool stationsRead = false;
            List<BotHideoutArea>? readStations()
            {
                if (!stationsRead)
                {
                    stationsRead = true;
                    try
                    {
                        stations = getPmcData(sessionId).Hideout?.Areas;
                    }
                    catch (Exception)
                    {
                        stations = null;
                    }
                }
                return stations;
            }

            foreach ((HideoutAreas area, LinkedList<QueuedProductionRequest> queue) in data.AreaQueues.OrderBy(pair => (int)pair.Key))
            {
                if (runtime.AreaStartedAt.TryGetValue((int)area, out long startedAt)
                    && now - startedAt < AreaStartGraceSeconds)
                    continue;
                if (queue.Any(queued => queued.Status is QueueEntryStatus.Claimed or QueueEntryStatus.Starting))
                    continue;
                telemetry.AreaSlots.TryGetValue((int)area, out AreaSlotTelemetry? slot);
                runningByArea.TryGetValue((int)area, out int running);
                int capacity = slot?.Capacity ?? 1;
                int occupied = Math.Max(slot?.Occupied ?? 0, running);

                QueuedProductionRequest? entry = pickNextForStation(queue, capacity, occupied, busyRecipes, now, toolsFree);
                if (entry == null)
                    continue;
                HideoutProduction? production = getProductionRecipe(entry.RecipeId);
                string? notReady = production == null
                    ? null
                    : stationLevelBlock(readStations(), area, requiredStationLevel(production));
                if (notReady != null)
                {
                    changed |= noteWaiting(entry, notReady, now);
                    continue;
                }
                if (slot != null && !slot.CanStart)
                {
                    changed |= noteWaiting(entry, StationPowerMessage, now);
                    continue;
                }
                if (GetRecipeById(entry.RecipeId) == null)
                {
                    entry.Status = QueueEntryStatus.NeedsReview;
                    entry.LastError = "Recipe metadata is no longer available.";
                    entry.UpdatedAt = now;
                    changed = true;
                    continue;
                }

                entry.Status = QueueEntryStatus.Claimed;
                entry.LeaseUntil = now + ClaimLeaseSeconds;
                entry.RetryAt = null;
                entry.LastError = null;
                entry.AwaitingMaterials = false;
                entry.UpdatedAt = now;
                changed = true;
                return new QueueClaim
                {
                    QueueId = entry.QueueId,
                    RecipeId = entry.RecipeId,
                    AreaType = (int)area
                };
            }

            return null;
        }
        internal static QueuedProductionRequest? pickNextForStation(
            IEnumerable<QueuedProductionRequest> queue,
            int capacity,
            int occupied,
            ISet<string> busyRecipes,
            long now,
            Func<QueuedProductionRequest, bool> toolsFree)
        {
            List<QueuedProductionRequest> entries = queue.ToList();
            int taken = occupied + entries.Count(entry => entry.Status is QueueEntryStatus.Claimed or QueueEntryStatus.Starting);
            if (taken >= capacity)
                return null;

            bool extraSlot = taken > 0;
            foreach (QueuedProductionRequest entry in entries)
            {
                if (entry.Status is QueueEntryStatus.Claimed or QueueEntryStatus.Starting)
                    continue;
                if (entry.Status != QueueEntryStatus.Queued || entry.RetryAt > now)
                    return null;
                if (busyRecipes.Contains(entry.RecipeId))
                    continue;
                if (extraSlot && !toolsFree(entry))
                    continue;
                return entry;
            }

            return null;
        }
        internal static bool checkToolsWithBackoff(
            Dictionary<string, long> toolWaitUntil,
            QueuedProductionRequest candidate,
            long now,
            Func<bool> check)
        {
            if (toolWaitUntil.TryGetValue(candidate.QueueId, out long until) && now < until)
                return false;

            bool free = check();
            if (free)
                toolWaitUntil.Remove(candidate.QueueId);
            else
                toolWaitUntil[candidate.QueueId] = now + ToolRecheckSeconds;
            return free;
        }
        private bool hasToolsInStash(Func<ServerInventorySnapshot> stash, string recipeId)
        {
            _ = GetRecipes();
            List<Requirement>? requirements = null;
            lock (recipeCacheLock)
                cachedRequirementSources?.TryGetValue(recipeId, out requirements);
            if (requirements == null)
                return true;

            try
            {
                ServerInventorySnapshot? snapshot = null;
                foreach (Requirement requirement in requirements)
                {
                    if (requirement.Type != "Tool")
                        continue;
                    snapshot ??= stash();
                    if (getSuitableItems(snapshot, requirement).Sum(stackCount) < requirementCount(requirement))
                        return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "[CraftQueue] Tool check for {RecipeId} failed; the extra slot waits.", recipeId);
                return false;
            }
        }
        private int profileProductionCapacity(PmcData pmcData)
        {
            if (!hasEliteSkill(pmcData, SkillTypes.Crafting))
                return 1;

            double extra = globalTable.Configuration?.SkillsSettings?.Crafting?.EliteExtraProductions ?? 0;
            return Math.Clamp(1 + (int)Math.Max(0, extra), 1, MaximumStationSlots);
        }
        private HashSet<HideoutAreas> getStationsNeedingPower()
        {
            var result = new HashSet<HideoutAreas>();
            foreach (HideoutArea area in stableSnapshot(hideoutTable.Areas) ?? [])
            {
                if (area?.NeedsFuel == true && area.Type is HideoutAreas type)
                    result.Add(type);
            }
            return result;
        }
        internal static int requiredStationLevel(HideoutProduction recipe)
        {
            int required = 1;
            foreach (Requirement? requirement in recipe.Requirements ?? [])
            {
                if (requirement?.Type == "Area"
                    && requirement.AreaType == (int?)recipe.AreaType
                    && requirement.RequiredLevel > required)
                    required = requirement.RequiredLevel.Value;
            }
            return required;
        }
        internal static string? stationLevelBlock(IEnumerable<BotHideoutArea>? stations, HideoutAreas area, int requiredLevel)
        {
            BotHideoutArea? station = stations?.FirstOrDefault(candidate => candidate?.Type == area);
            if (station == null)
                return null;

            int level = station.Level ?? 0;
            if (level >= requiredLevel)
                return null;
            return level <= 0
                ? StationNotBuiltMessage
                : $"Waiting for an upgrade: this recipe needs station level {requiredLevel}.";
        }
        private bool stationReadyFor(MongoId sessionId, string recipeId)
        {
            HideoutProduction? recipe = getProductionRecipe(recipeId);
            if (recipe?.AreaType is not HideoutAreas area)
                return true;

            try
            {
                return stationLevelBlock(getPmcData(sessionId).Hideout?.Areas, area, requiredStationLevel(recipe)) == null;
            }
            catch (Exception)
            {
                return true;
            }
        }
        internal static bool noteWaiting(QueuedProductionRequest entry, string reason, long now)
        {
            if (string.Equals(entry.LastError, reason, StringComparison.Ordinal))
                return false;
            entry.LastError = reason;
            entry.UpdatedAt = now;
            return true;
        }

        private static Dictionary<int, AreaSlotTelemetry> sanitizeAreaSlots(IEnumerable<AreaSlotTelemetry>? slots)
        {
            var result = new Dictionary<int, AreaSlotTelemetry>();
            foreach (AreaSlotTelemetry slot in (slots ?? []).Where(slot => slot != null).Take(MaximumReportedStations))
            {
                result[slot.AreaType] = new AreaSlotTelemetry
                {
                    AreaType = slot.AreaType,
                    Capacity = Math.Clamp(slot.Capacity, 1, MaximumStationSlots),
                    Occupied = Math.Max(0, slot.Occupied),
                    CanStart = slot.CanStart,
                    CompletedRecipeIds = (slot.CompletedRecipeIds ?? [])
                        .Where(recipeId => !string.IsNullOrWhiteSpace(recipeId))
                        .Take(MaximumStationSlots * 4)
                        .ToList()
                };
            }
            return result;
        }
        private bool expireAmbiguousEntries(MongoId sessionId, SessionRuntime runtime, CraftQueueData data, long now)
        {
            var expired = new List<(LinkedList<QueuedProductionRequest> Queue, QueuedProductionRequest Entry, HideoutAreas Area)>();
            foreach ((HideoutAreas area, LinkedList<QueuedProductionRequest> queue) in data.AreaQueues)
            {
                foreach (QueuedProductionRequest entry in queue)
                {
                    if (entry.Status is (QueueEntryStatus.Claimed or QueueEntryStatus.Starting)
                        && entry.LeaseUntil.HasValue
                        && entry.LeaseUntil.Value <= now)
                        expired.Add((queue, entry, area));
                }
            }

            if (expired.Count == 0)
                return false;

            Dictionary<string, long>? activeKeys = null;
            try
            {
                activeKeys = getActiveProductionKeys(getPmcData(sessionId));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[CraftQueue] Could not read the profile while resolving expired claims for {ProfileId}.", sessionId);
            }

            foreach ((LinkedList<QueuedProductionRequest> queue, QueuedProductionRequest entry, HideoutAreas area) in expired)
            {
                if (activeKeys == null)
                {
                    entry.Status = QueueEntryStatus.NeedsReview;
                    entry.LeaseUntil = null;
                    entry.RetryAt = null;
                    entry.LastError = "The client did not confirm whether this craft started. Check the hideout before retrying.";
                    entry.UpdatedAt = now;
                    continue;
                }
                bool startedByThisClaim =
                    activeKeys.TryGetValue(productionKey(area, entry.RecipeId), out long startedAt)
                    && startedAt >= entry.UpdatedAt - ClaimLeaseSeconds;

                if (startedByThisClaim)
                {
                    queue.Remove(entry);
                    runtime.RecentlyConfirmedQueueIds[entry.QueueId] = now + CommandRetentionSeconds;
                    runtime.AreaStartedAt[(int)area] = now;
                    logger.LogInformation(
                        "[CraftQueue] Reconciled unconfirmed craft {RecipeId} against the profile and removed queue entry {QueueId}.",
                        entry.RecipeId,
                        entry.QueueId);
                    continue;
                }

                entry.AttemptCount++;
                entry.Status = QueueEntryStatus.Queued;
                entry.LeaseUntil = null;
                entry.AwaitingMaterials = false;
                entry.RetryAt = now + retryDelaySeconds(entry.AttemptCount);
                entry.LastError = "EFT did not start this craft in time; CraftQueue will retry it.";
                entry.UpdatedAt = now;
            }

            return true;
        }

        private static bool reconcileConfirmedProductions(CraftQueueData data, SessionRuntime runtime, long now)
        {
            bool changed = false;
            foreach (ActiveProductionTelemetry production in runtime.Telemetry?.Productions ?? [])
            {
                if (!data.AreaQueues.TryGetValue((HideoutAreas)production.AreaType, out LinkedList<QueuedProductionRequest>? queue))
                    continue;

                QueuedProductionRequest? entry = queue.FirstOrDefault(
                    queued => queued.RecipeId == production.RecipeId
                        && queued.Status is QueueEntryStatus.Claimed or QueueEntryStatus.Starting);
                if (entry == null)
                    continue;

                queue.Remove(entry);
                runtime.RecentlyConfirmedQueueIds[entry.QueueId] = now + CommandRetentionSeconds;
                changed = true;
            }

            return changed;
        }

        private static List<QueueEntryView> createQueueView(CraftQueueData data)
        {
            var result = new List<QueueEntryView>();
            foreach ((HideoutAreas area, LinkedList<QueuedProductionRequest> queue) in data.AreaQueues.OrderBy(pair => (int)pair.Key))
            {
                result.AddRange(queue.Select(entry => new QueueEntryView
                {
                    QueueId = entry.QueueId,
                    RecipeId = entry.RecipeId,
                    AreaType = (int)area,
                    Status = entry.Status.ToString(),
                    LastError = entry.LastError,
                    RetryAt = entry.RetryAt,
                    AttemptCount = entry.AttemptCount,
                    CreatedAt = entry.CreatedAt
                }));
            }

            return result;
        }

        private static QueuedProductionRequest? findQueueEntry(CraftQueueData data, string queueId)
        {
            return data.AreaQueues.Values.SelectMany(queue => queue).FirstOrDefault(entry => entry.QueueId == queueId);
        }

        private static int countQueueEntries(CraftQueueData data)
        {
            return data.AreaQueues.Values.Sum(queue => queue.Count);
        }

        private static bool hasFreshTelemetry(SessionRuntime runtime, long now)
        {
            return runtime.Telemetry != null && now - runtime.Telemetry.ReceivedAt <= TelemetryFreshSeconds;
        }

        private static void cleanupRuntime(SessionRuntime runtime, long now)
        {
            foreach (ClientCommand command in runtime.Commands.Values)
            {
                if (command.Status != ClientCommandStatus.Completed && command.ExpiresAt <= now)
                    completeCommand(command, false, "The EFT client did not process this command before it expired.", now);
            }

            foreach (string commandId in runtime.Commands
                .Where(pair => pair.Value.CompletedAt.HasValue && pair.Value.CompletedAt.Value < now - CommandRetentionSeconds)
                .Select(pair => pair.Key)
                .ToArray())
            {
                runtime.Commands.Remove(commandId);
            }

            foreach (string queueId in runtime.RecentlyConfirmedQueueIds
                .Where(pair => pair.Value <= now)
                .Select(pair => pair.Key)
                .ToArray())
            {
                runtime.RecentlyConfirmedQueueIds.Remove(queueId);
            }

            foreach (string queueId in runtime.ToolWaitUntil
                .Where(pair => pair.Value <= now)
                .Select(pair => pair.Key)
                .ToArray())
            {
                runtime.ToolWaitUntil.Remove(queueId);
            }
        }

        private SessionRuntime getRuntime(MongoId sessionId)
        {
            return sessions.GetOrAdd(sessionId.ToString(), _ => new SessionRuntime());
        }

        private static long unixNow()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        private string resolveCategory(MongoId endProductId, Dictionary<MongoId, TemplateItem> items)
        {
            if (!items.TryGetValue(endProductId, out TemplateItem? item) || item == null)
                return "Other";

            MongoId current = item.Parent;
            for (int depth = 0; depth < 5; depth++)
            {
                if (current == default)
                    break;
                string? name = getCategoryName(current.ToString());
                if (name != null)
                    return name;
                if (!items.TryGetValue(current, out TemplateItem? parentItem) || parentItem == null)
                    break;
                current = parentItem.Parent;
            }

            return "Other";
        }

        private static string? getCategoryName(string templateId)
        {
            return templateId switch
            {
                "5485a8684bdc2da71d8b4567" => "Ammo",
                "543be5cb4bdc2deb348b4568" => "Ammo containers",
                "5448e54d4bdc2dcc718b4568" => "Armor",
                "5448e53e4bdc2d60728b4567" => "Backpacks",
                "5448eb774bdc2d0a728b4567" => "Barter items",
                "543be5664bdc2dd4348b4569" => "Containers",
                "5448e8d64bdc2dce718b4568" => "Drinks",
                "5448f3a14bdc2d27728b4569" => "Drugs",
                "5422acb9af1c889c16000029" => "Equipment",
                "5448e8d04bdc2ddf718b4569" => "Food",
                "5447e1d04bdc2dff2f8b4567" => "Grenades",
                "5795f317245977243854e041" => "Keys",
                "543be5e94bdc2df1348b4568" => "Keys",
                "5448f39d4bdc2d0a728b4568" => "Medical",
                "5448f3ac4bdc2dce718b4569" => "Medical",
                "5448f3a64bdc2d60728b456a" => "Stimulants",
                "55802f4a4bdc2ddb688b4569" => "Provisions",
                "5a341c4086f77401f2541505" => "Headwear",
                "5447bedf4bdc2d87278b4568" => "Weapons",
                "5447bed64bdc2d97278b4568" => "Weapons",
                "6ae86457db4fb4804a063189" => "Weapons",
                "5447b5cf4bdc2d65278b4567" => "Weapons",
                "5447b5e04bdc2d62278b4567" => "Weapons",
                "5447b5f14bdc2d61278b4567" => "Weapons",
                "5447b5fc4bdc2d87278b4567" => "Weapons",
                "5447b6094bdc2dc3278b4567" => "Weapons",
                "5447b6194bdc2d67278b4567" => "Weapons",
                "5447b6254bdc2dc3278b4568" => "Weapons",
                "617f1ef5e8b54b0998387733" => "Weapons",
                "5447bee84bdc2dc3278b4569" => "Weapon mods",
                _ => null
            };
        }
    }

    internal sealed class SessionRuntime
    {
        public object Sync { get; } = new();
        public bool InRaid { get; set; }
        public long RaidStateChangedAt { get; set; }
        public ClientTelemetrySnapshot? Telemetry { get; set; }
        public Dictionary<string, ClientCommand> Commands { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> RecentlyConfirmedQueueIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> ProductionRetryAt { get; } = new(StringComparer.Ordinal);
        public Dictionary<int, long> AreaStartedAt { get; } = [];
        public Dictionary<string, long> ToolWaitUntil { get; } = new(StringComparer.Ordinal);
        public Task ProfileSaveTask { get; set; } = Task.CompletedTask;
        public bool ProfileSaveQueued { get; set; }
        public int ProfileSaveFailures { get; set; }
        public long ConfirmSequence { get; set; }
        public Dictionary<string, List<int>>? AvailabilityCache { get; set; }
        public long AvailabilityCacheAtMs { get; set; }
        public string? AvailabilityCacheKey { get; set; }
        public string? RecipeIdsHash { get; set; }
        public bool LedgerReconciled { get; set; }
    }

    internal sealed record ServerCraftPlan(
        HideoutAreas Area,
        HideoutProduction Recipe);

    internal sealed class ServerInventorySnapshot
    {
        private readonly Dictionary<MongoId, List<Item>> itemsByTemplate;
        private readonly Dictionary<string, List<Item>> childrenByParent;
        private readonly Dictionary<MongoId, TemplateItem> templates;
        private readonly Dictionary<MongoId, bool> emptyItemCache = [];
        private readonly Dictionary<MongoId, bool> functionalItemCache = [];

        public ServerInventorySnapshot(
            List<Item> stashItems,
            List<Item> allItems,
            Dictionary<MongoId, TemplateItem> templates)
        {
            StashItems = stashItems;
            this.templates = templates;
            itemsByTemplate = stashItems
                .GroupBy(item => item.Template)
                .ToDictionary(group => group.Key, group => group.ToList());
            childrenByParent = allItems
                .Where(item => !string.IsNullOrEmpty(item.ParentId))
                .GroupBy(item => item.ParentId!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        }

        public List<Item> StashItems { get; }

        public IReadOnlyList<Item> GetItems(MongoId templateId)
        {
            return itemsByTemplate.TryGetValue(templateId, out List<Item>? items) ? items : [];
        }

        public bool TryGetTemplate(MongoId templateId, out TemplateItem? template)
        {
            bool found = templates.TryGetValue(templateId, out TemplateItem? value);
            template = value;
            return found;
        }

        public bool IsEmptyRequirementItem(Item item)
        {
            if (emptyItemCache.TryGetValue(item.Id, out bool cached))
                return cached;

            bool empty = !childrenByParent.TryGetValue(item.Id.ToString(), out List<Item>? children)
                || children.All(child => child.Location == null);

            emptyItemCache[item.Id] = empty;
            return empty;
        }

        public bool HasRequiredParts(Item item)
        {
            if (functionalItemCache.TryGetValue(item.Id, out bool cached))
                return cached;

            bool functional = true;
            var pending = new Stack<Item>();
            var visited = new HashSet<MongoId>();
            pending.Push(item);
            while (pending.Count > 0 && functional)
            {
                Item current = pending.Pop();
                if (!visited.Add(current.Id))
                    continue;
                if (!templates.TryGetValue(current.Template, out TemplateItem? template))
                {
                    functional = false;
                    break;
                }

                childrenByParent.TryGetValue(current.Id.ToString(), out List<Item>? children);
                foreach (var required in template.Properties?.Slots?.Where(slot => slot.Required == true) ?? [])
                {
                    if (children?.Any(child => child.Location == null && child.SlotId == required.Name) != true)
                    {
                        functional = false;
                        break;
                    }
                }

                foreach (Item child in children?.Where(child => child.Location == null) ?? [])
                    pending.Push(child);
            }

            functionalItemCache[item.Id] = functional;
            return functional;
        }
    }

    internal sealed class ClientTelemetrySnapshot
    {
        public long ReceivedAt { get; set; }
        public List<ActiveProductionTelemetry> Productions { get; set; } = [];
        public Dictionary<int, AreaSlotTelemetry> AreaSlots { get; set; } = [];
        public HashSet<string> AvailableRecipeIds { get; set; } = new(StringComparer.Ordinal);
        public bool RecipeListKnown { get; set; }
    }

    public sealed class CraftQueueState
    {
        public bool ClientOnline { get; set; }
        public bool RaidAutomationActive { get; set; }
        public bool ProfileView { get; set; }
        public bool RecipeListAvailable { get; set; }
        public Dictionary<string, List<int>> MaterialAvailability { get; set; } = [];
        public Dictionary<string, List<int>>? RequirementNeeds { get; set; }
        public Dictionary<string, int>? CraftTimes { get; set; }
        public List<ActiveProductionView> ActiveProductions { get; set; } = [];
        public List<string> AvailableRecipeIds { get; set; } = [];
        public List<QueueEntryView> QueueEntries { get; set; } = [];
        public List<ClientCommand> Commands { get; set; } = [];
    }

    public sealed class ActiveProductionView
    {
        public string RecipeId { get; set; } = "";
        public string ProductName { get; set; } = "";
        public int AreaType { get; set; }
        public int TimeLeft { get; set; }
        public int ProductionTime { get; set; }
        public double ProgressRate { get; set; } = 1;
        public bool Slowed { get; set; }
        public string InstanceId { get; set; } = "";
    }

    public sealed class RecipeInfo
    {
        public bool IsScavCase { get; set; }

        public string RecipeId { get; set; } = "";
        public string EndProduct { get; set; } = "";
        public string ProductName { get; set; } = "";
        public int AreaType { get; set; }
        public int ProductionTime { get; set; }
        public List<RecipeRequirement> Requirements { get; set; } = [];
        public int ProductCount { get; set; } = 1;
        public int MaterialCost { get; set; }
        public int ProductValue { get; set; }
        public int Profit { get; set; }
        public int ProfitPerHour { get; set; }
    }

    public sealed class RecipeRequirement
    {
        public string TemplateId { get; set; } = "";
        public string Name { get; set; } = "";
        public int Count { get; set; }
        public bool IsTool { get; set; }
    }
}
