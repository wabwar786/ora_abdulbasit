using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Orapmshms.Models;
using Orapmshms.Services.AvailabilityJobs;

namespace Orapmshms.Services;

public sealed class AvailabilityService : IAvailabilityService
{
    private readonly string _connectionString;
    private readonly IHotelClock _hotelClock;
    private readonly IAvailabilityChannelSyncQueue _channelSyncQueue;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AvailabilityService> _logger;
    // A save invalidates every cached range for this hotel, including overlapping ranges.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> RestrictionRevisions =
        new(StringComparer.OrdinalIgnoreCase);

    private static long RestrictionRevision(string hotelId) =>
        RestrictionRevisions.GetOrAdd(hotelId.Trim(), 0);

    private static void InvalidateRestrictionRanges(string hotelId) =>
        RestrictionRevisions.AddOrUpdate(hotelId.Trim(), 1, (_, revision) => revision + 1);

    public AvailabilityService(
        IConfiguration configuration,
        IHotelClock hotelClock,
        IAvailabilityChannelSyncQueue channelSyncQueue,
        IMemoryCache cache,
        ILogger<AvailabilityService> logger)
    {
        _connectionString = configuration.GetConnectionString("con") ?? string.Empty;
        _hotelClock = hotelClock;
        _channelSyncQueue = channelSyncQueue;
        _cache = cache;
        _logger = logger;
    }

    public async Task<AvailabilityPageViewModel> GetPageAsync(
        string hotelId,
        string hotelName,
        string userId,
        string role,
        DateTime startDate,
        DateTime endDate,
        string? categoryId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var today = _hotelClock.GetHotelToday(hotelId);
        startDate = startDate.Date;
        endDate = endDate.Date;
        if (endDate < startDate) (startDate, endDate) = (endDate, startDate);

        // Cache only lightweight configuration/permission metadata for a short time.
        // Live availability/rates/occupancy are never cached. This keeps date navigation
        // responsive without making the inventory figures stale.
        var permissionsTask = LoadAvailabilityPermissionsCachedAsync(
            hotelId, userId, cancellationToken);
        var categoriesTask = LoadCategoriesCachedAsync(
            hotelId, cancellationToken);
        var hotelBaseRateTask = LoadHotelBaseRateCachedAsync(
            hotelId, cancellationToken);
        var isRoundTotalTask = LoadHotelRoundTotalCachedAsync(
            hotelId, cancellationToken);

        var weekendTask = HotelWeekendPermission.IsFridaySaturdayAsync(
            _connectionString, hotelId, cancellationToken);

        await Task.WhenAll(permissionsTask, categoriesTask, hotelBaseRateTask, isRoundTotalTask, weekendTask);
        var fridaySaturdayWeekend = await weekendTask;
        var permissions = await permissionsTask;
        var allCategories = await categoriesTask;
        var hotelBaseRate = await hotelBaseRateTask;
        var isRoundTotal = await isRoundTotalTask;

        var metadataTask = LoadGridMetadataCachedAsync(
            hotelId, permissions.MenuId, cancellationToken);

        // Port of the WebForms PermissionHelper rules used by AvailabilitySetup.aspx.cs.
        var canUpdateAvailability = role.Equals("hotel", StringComparison.OrdinalIgnoreCase) ||
                                    role.Equals("manager", StringComparison.OrdinalIgnoreCase);

        // WebForms AvailabilitySetup renders Auto Update independently of the manual
        // Save button role check. A valid page session should therefore still see it.
        var canRunAutoUpdate = !string.IsNullOrWhiteSpace(hotelId) &&
                               !string.IsNullOrWhiteSpace(userId);
        var canUpdateRate = permissions.HasAction("RateUpdate");
        var canBulkRateUpdate = permissions.HasAction("BulkRateUpdate");
        var canUpdateRestriction = permissions.HasAction("RestrictionUpdate") ||
                                   permissions.HasAction("RestrictionsUpdate") ||
                                   canUpdateRate;

        var visibleCategories = string.IsNullOrWhiteSpace(categoryId)
            ? allCategories
            : allCategories.Where(x => x.CategoryId.Equals(categoryId, StringComparison.OrdinalIgnoreCase)).ToList();

        var metadata = await metadataTask;
        var restrictionFeatures = metadata.Features;
        var allowDerivedRateEditing = metadata.AllowDerived;

        var model = new AvailabilityPageViewModel
        {
            HotelId = hotelId,
            HotelName = hotelName,
            StartDate = startDate,
            EndDate = endDate,
            HotelToday = today,
            SelectedCategoryId = categoryId?.Trim() ?? string.Empty,
            CanUpdateAvailability = canUpdateAvailability,
            CanRunAutoUpdate = canRunAutoUpdate,
            CanUpdateRate = canUpdateRate,
            CanBulkRateUpdate = canBulkRateUpdate,
            CanUpdateRestriction = canUpdateRestriction,
            CanEdit = canUpdateAvailability || canUpdateRate || canUpdateRestriction,
            AllowDerivedRateEditing = allowDerivedRateEditing,
            HotelBaseRate = hotelBaseRate,
            IsRoundTotal = isRoundTotal,
            CategoryOptions = allCategories.Select(x => new AvailabilityCategoryOption
            {
                CategoryId = x.CategoryId,
                Name = x.Name
            }).ToList()
        };

        for (var date = startDate; date <= endDate; date = date.AddDays(1))
        {
            model.Dates.Add(new AvailabilityDateHeader
            {
                Date = date,
                FridaySaturdayWeekend = fridaySaturdayWeekend,
                IsToday = date == today
            });
        }

        if (visibleCategories.Count == 0)
            return model;

        var categoryIds = visibleCategories.Select(x => x.CategoryId).ToList();
        var occupancyCategoryNames = visibleCategories
            .Select(x => x.Name)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // category_plan contains live prices. Read it on each inventory page
        // request; caching even for five seconds can show the previous base rate
        // immediately after a successful Rate Plans save.
        var plansTask = LoadPlansCachedAsync(
            hotelId, categoryIds, cancellationToken);
        var availabilityTask = WithConnectionAsync(
            connection => LoadAvailabilityAsync(connection, hotelId, categoryIds, startDate, endDate, cancellationToken),
            cancellationToken);
        var restrictionRevision = RestrictionRevision(hotelId);
        var ratesTask = WithConnectionAsync(
            connection => LoadRatesAsync(connection, hotelId, categoryIds, startDate, endDate, cancellationToken, includeRestrictionDetails: true),
            cancellationToken);
        var yieldLegendTask = LoadYieldLegendAsync(hotelId, cancellationToken);
        var occupiedTask = WithConnectionAsync(
            connection => LoadOccupiedCountsAsync(connection, hotelId, occupancyCategoryNames, startDate, endDate, cancellationToken),
            cancellationToken);

        await Task.WhenAll(plansTask, availabilityTask, ratesTask, occupiedTask, yieldLegendTask);
        var plans = await plansTask;
        var availability = await availabilityTask;
        var rates = await ratesTask;
        var occupied = await occupiedTask;
        var legend = await yieldLegendTask;
        model.YieldLegendUnavailable = legend == null;
        var rulesById = (legend ?? new List<YieldRuleListItem>()).ToDictionary(x => x.Id);
        var appliedIds = rates.Values.Where(x => x.UploadFrom == "2" && x.AppliedYieldRuleId.HasValue)
            .Select(x => x.AppliedYieldRuleId!.Value).ToHashSet();
        model.YieldLegendRules = rulesById.Values.Where(x => x.IsActive || appliedIds.Contains(x.Id)).ToList();

        // Resolve only SYNTHETIC defaults for missing days. An actual datesrates
        // row must retain its stored selling price, even when a legacy row has
        // uploadfrom=0. Restrictions and source flags are never modified here.
        ApplyEffectivePlanRates(plans, rates, startDate, endDate);

        // The live grid query already contains restriction columns. Prime a short-lived
        // per-plan cache from that same result so expanding restrictions normally needs
        // no additional SQL query. This mirrors the WebForms preload strategy while
        // still creating restriction DOM only when the user opens a plan.
        PrimeRestrictionRangeCache(hotelId, startDate, endDate, plans, rates, restrictionRevision);

        foreach (var category in visibleCategories)
        {
            var categoryPlans = plans
                .Where(x => x.CategoryId.Equals(category.CategoryId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var gridCategory = new AvailabilityGridCategory
            {
                CategoryId = category.CategoryId,
                Name = category.Name,
                TotalRooms = category.TotalRooms,
                Currency = categoryPlans.FirstOrDefault()?.Currency ?? string.Empty
            };

            var availabilityRow = new AvailabilityGridRow
            {
                RowType = "availability",
                PlanId = categoryPlans.FirstOrDefault()?.PlanId ?? string.Empty,
                PlanName = "Availability",
                Editable = model.CanUpdateAvailability,
                BulkEditable = model.CanUpdateAvailability
            };

            foreach (var header in model.Dates)
            {
                availability.TryGetValue((category.CategoryId, header.Date), out var av);
                var avExists = av != null;
                availabilityRow.Cells.Add(new AvailabilityGridCell
                {
                    Date = header.Date,
                    Value = av?.Value ?? category.TotalRooms.ToString(CultureInfo.InvariantCulture),
                    Upload = av?.Upload ?? string.Empty,
                    IsPast = header.Date < today,
                    IsWeekend = header.IsWeekend,
                    IsToday = header.IsToday,
                    Exists = avExists,
                    VisualState = AvailabilityVisualState(header.Date, today, avExists, av?.Upload, av?.Value)
                });
            }
            gridCategory.Rows.Add(availabilityRow);

            foreach (var plan in categoryPlans)
            {
                var rateRow = new AvailabilityGridRow
                {
                    RowType = "rate",
                    PlanId = plan.PlanId,
                    PlanName = plan.PlanName,
                    ParentPlanName = plan.ParentPlanName,
                    IsDerived = plan.IsDerived,
                    Editable = model.CanUpdateRate && (!plan.IsDerived || model.AllowDerivedRateEditing),
                    BulkEditable = model.CanBulkRateUpdate && (!plan.IsDerived || model.AllowDerivedRateEditing)
                };

                foreach (var header in model.Dates)
                {
                    rates.TryGetValue((category.CategoryId, plan.PlanId, header.Date), out var rate);
                    YieldRuleListItem? appliedRule = null;
                    if (rate?.UploadFrom == "2" && rate.AppliedYieldRuleId is int ruleId)
                        rulesById.TryGetValue(ruleId, out appliedRule);
                    rateRow.Cells.Add(new AvailabilityGridCell
                    {
                        Date = header.Date,
                        Value = (rate?.Rate ?? plan.DefaultRate).ToString("0.00", CultureInfo.InvariantCulture),
                        Upload = rate?.Upload ?? string.Empty,
                        UploadFrom = rate?.UploadFrom ?? "0",
                        IsPast = header.Date < today,
                        IsWeekend = header.IsWeekend,
                        IsToday = header.IsToday,
                        Exists = rate != null,
                        EffectiveStopSell = rate?.EffectiveStopSell ?? false,
                        ManualStopSell = rate?.StopSell ?? false,
                        AppliedYieldRule = appliedRule,
                        PreYieldRate = appliedRule == null ? null : rate?.StoredPreYieldRate,
                        VisualState = RateVisualState(rate)
                    });
                }

                AddRestrictionRows(
                    rateRow, restrictionFeatures, model.CanUpdateRestriction);
                gridCategory.Rows.Add(rateRow);
            }

            // WebForms uses create_room.description as payments.Type for Net Booking.
            var occupancyName = category.Name;

            var netRow = new AvailabilityGridRow
            {
                RowType = "net",
                PlanName = "Net Booking",
                Editable = false
            };
            foreach (var header in model.Dates)
            {
                occupied.TryGetValue((occupancyName, header.Date), out var count);
                netRow.Cells.Add(new AvailabilityGridCell
                {
                    Date = header.Date,
                    Value = count.ToString(CultureInfo.InvariantCulture),
                    IsPast = header.Date < today,
                    IsWeekend = header.IsWeekend,
                    IsToday = header.IsToday
                });
            }
            gridCategory.Rows.Add(netRow);
            model.Categories.Add(gridCategory);
        }

        return model;
    }

    public async Task<AvailabilitySaveResult> SaveChangesAsync(
        string hotelId,
        string userId,
        string userName,
        string role,
        string ip,
        AvailabilitySaveRequest request,
        CancellationToken cancellationToken = default, string pcName = "")
    {
        EnsureConfigured();
        if (request?.Changes == null || request.Changes.Count == 0)
            return new AvailabilitySaveResult(false, "No changed cells were supplied.");

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var permissions = await LoadAvailabilityPermissionsAsync(connection, hotelId, userId, cancellationToken);
        var canUpdateAvailability = role.Equals("hotel", StringComparison.OrdinalIgnoreCase) ||
                                    role.Equals("manager", StringComparison.OrdinalIgnoreCase);
        var canUpdateRate = permissions.HasAction("RateUpdate");
        var allowDerived = await IsDerivedRateEditingAllowedAsync(connection, hotelId, permissions.MenuId, cancellationToken);
        var hotelBaseRate = await GetHotelBaseRateAsync(connection, hotelId, cancellationToken);
        var today = _hotelClock.GetHotelToday(hotelId);
        var currentDateText = _hotelClock.GetHotelNow(hotelId).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var systemName = Environment.MachineName;
        var normalized = request.Changes
            .Where(x => x != null)
            .GroupBy(x => new
            {
                Category = x.CategoryId?.Trim() ?? string.Empty,
                Plan = x.PlanId?.Trim() ?? string.Empty,
                Type = x.RowType?.Trim().ToLowerInvariant() ?? string.Empty,
                Date = x.Date?.Trim() ?? string.Empty
            })
            .Select(g => g.Last())
            .ToList();

        var planCache = new Dictionary<string, List<AvailabilityDbPlan>>(StringComparer.OrdinalIgnoreCase);
        var rateSyncJobs = new List<(string CategoryId, DateTime Date, List<string> PlanIds)>();
        var saved = 0;
        var skippedBelowBase = 0;
        var audit = RateAuditMetadata.Create(hotelId, "Availability", "CellRateUpdate", userId, userName, ip, pcName);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var auditDates = normalized
                .Where(x => string.Equals(x.RowType, "rate", StringComparison.OrdinalIgnoreCase))
                .Select(x => DateTime.TryParseExact(x.Date?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var d) ? (DateTime?)d.Date : null)
                .Where(x => x.HasValue).Select(x => x!.Value).ToList();
            var auditCategories = normalized.Select(x => x.CategoryId?.Trim() ?? "")
                .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (auditDates.Count > 0)
                await RateAuditContext.CaptureDailyAsync(connection, audit, auditDates.Min(), auditDates.Max(),
                    cancellationToken, transaction, categoryIds: auditCategories);
            foreach (var change in normalized)
            {
                if (string.IsNullOrWhiteSpace(change.CategoryId) ||
                    !DateTime.TryParseExact(change.Date?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    throw new InvalidOperationException("A changed cell contains an invalid category or date.");

                if (date.Date < today)
                    continue;

                var rowType = (change.RowType ?? string.Empty).Trim().ToLowerInvariant();
                if (rowType == "availability")
                {
                    if (!canUpdateAvailability)
                        throw new UnauthorizedAccessException("You do not have permission to update availability.");
                    if (!int.TryParse(change.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rooms) || rooms < 0)
                        throw new InvalidOperationException($"Invalid availability for {date:dd MMM yyyy}.");

                    await UpsertAvailabilityAsync(
                        connection,
                        transaction,
                        hotelId,
                        change.CategoryId.Trim(),
                        date.Date,
                        rooms,
                        userName,
                        systemName,
                        ip,
                        currentDateText,
                        cancellationToken);
                    saved++;
                    continue;
                }

                if (rowType != "rate")
                    continue;

                if (!canUpdateRate)
                    throw new UnauthorizedAccessException("You do not have permission to update rates.");

                if (string.IsNullOrWhiteSpace(change.PlanId))
                    throw new InvalidOperationException("Rate plan is missing.");

                var rateText = (change.Value ?? string.Empty).Trim();
                if (!Regex.IsMatch(rateText, @"^\d+(?:\.\d{1,2})?$") ||
                    !decimal.TryParse(rateText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var enteredRate) ||
                    enteredRate <= 0m)
                {
                    throw new InvalidOperationException("Enter a valid rate using numbers only, with up to 2 decimal places.");
                }
                // Match WebForms Save All behaviour: a date below the hotel base rate
                // is not saved, but it must not prevent the other valid date changes
                // from being committed.
                if (hotelBaseRate > 0m && enteredRate < hotelBaseRate)
                {
                    skippedBelowBase++;
                    continue;
                }

                if (!planCache.TryGetValue(change.CategoryId, out var categoryPlans))
                {
                    categoryPlans = await LoadPlansAsync(connection, hotelId, new List<string> { change.CategoryId.Trim() }, cancellationToken, transaction);
                    planCache[change.CategoryId] = categoryPlans;
                }

                var selected = categoryPlans.FirstOrDefault(x => x.PlanId.Equals(change.PlanId.Trim(), StringComparison.OrdinalIgnoreCase));
                if (selected == null)
                    throw new InvalidOperationException("The selected rate plan was not found.");
                if (selected.IsDerived && !allowDerived)
                    throw new InvalidOperationException($"{selected.PlanName} is a derived rate plan and is read-only for this hotel.");

                var calculatedRates = BuildAffectedRates(categoryPlans, selected, enteredRate);
                // WebForms SaveSingleRate reverses the selected plan adjustment first,
                // then RateSaveService reapplies it and propagates every derived descendant.
                var rootBaseRate = ReverseAdjustment(enteredRate, selected.Adjustment, selected.ChangeType);
                rootBaseRate = Math.Round(rootBaseRate, 4, MidpointRounding.AwayFromZero);

                foreach (var item in calculatedRates)
                {
                    await UpsertRateAsync(
                        connection,
                        transaction,
                        hotelId,
                        change.CategoryId.Trim(),
                        item.Plan.PlanId,
                        date.Date,
                        item.Rate,
                        rootBaseRate,
                        userName,
                        systemName,
                        ip,
                        cancellationToken);
                }
                rateSyncJobs.Add((change.CategoryId.Trim(), date.Date, calculatedRates.Select(x => x.Plan.PlanId).Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
                saved++;
            }

            if (auditDates.Count > 0)
                await RateAuditContext.WriteDailyAsync(connection, audit, auditDates.Min(), auditDates.Max(),
                    cancellationToken, transaction, categoryIds: auditCategories);
            await transaction.CommitAsync(cancellationToken);
            foreach (var job in rateSyncJobs)
            {
                _channelSyncQueue.Queue(new AvailabilityChannelSyncJob(
                    AvailabilityChannelSyncKind.Rates, hotelId, job.Date, job.Date, job.PlanIds, new[] { job.CategoryId }, audit));
            }
            if (saved == 0 && skippedBelowBase > 0)
            {
                return new AvailabilitySaveResult(
                    false,
                    skippedBelowBase == 1
                        ? $"Rate cannot be less than the base rate {hotelBaseRate:0.00}. The rate was not saved."
                        : $"{skippedBelowBase} rates are below the base rate {hotelBaseRate:0.00} and were not saved.",
                    0);
            }

            var message = saved == 1 ? "1 change saved." : $"{saved} changes saved.";
            if (skippedBelowBase > 0)
            {
                message += skippedBelowBase == 1
                    ? $" 1 rate below the base rate {hotelBaseRate:0.00} was not saved."
                    : $" {skippedBelowBase} rates below the base rate {hotelBaseRate:0.00} were not saved.";
            }

            return new AvailabilitySaveResult(true, message, saved);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _logger.LogWarning(ex, "Availability save failed for hotel {HotelId}.", hotelId);
            return new AvailabilitySaveResult(false, ex.Message, saved);
        }
    }

    private sealed record RestrictionTarget(AvailabilityDbPlan Plan, bool AddedAsDerived);

    // Resolves all descendants, including derived-of-derived plans, per room category.
    // Uses the same plan-name relationship as BuildAffectedRates for normal rate edits.
    // Existing descendants explicitly selected are not duplicated in a bulk request.
    private static List<RestrictionTarget> ExpandRestrictionPlans(
        IReadOnlyList<AvailabilityDbPlan> plans,
        string categoryId,
        IReadOnlyCollection<string> selectedPlanIds,
        bool includeDerived = true)
    {
        var inCategory = plans.Where(p => p.CategoryId.Equals(categoryId, StringComparison.OrdinalIgnoreCase))
            .GroupBy(p => p.PlanId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        var explicitIds = new HashSet<string>(selectedPlanIds, StringComparer.OrdinalIgnoreCase);
        var missing = explicitIds.Where(id => !inCategory.Any(p => p.PlanId.Equals(id, StringComparison.OrdinalIgnoreCase))).ToList();
        if (missing.Count > 0)
            throw new ArgumentException("One or more selected rate plans are not configured for this room category.");

        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<RestrictionTarget>();
        var queue = new Queue<AvailabilityDbPlan>();
        foreach (var plan in inCategory.Where(p => explicitIds.Contains(p.PlanId)))
        {
            if (!added.Add(plan.PlanId)) continue;
            result.Add(new RestrictionTarget(plan, false));
            queue.Enqueue(plan);
        }
        // The checkbox is opt-in: without it, only the explicitly selected plans are saved.
        // Explicitly selected derived plans are still updated even when this is false.
        if (!includeDerived) return result;
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            foreach (var child in inCategory.Where(p => !string.IsNullOrWhiteSpace(p.ParentPlanName) &&
                         p.ParentPlanName.Equals(parent.PlanName, StringComparison.OrdinalIgnoreCase)))
            {
                if (!added.Add(child.PlanId)) continue; // Also guards invalid cycles.
                result.Add(new RestrictionTarget(child, !explicitIds.Contains(child.PlanId)));
                queue.Enqueue(child);
            }
        }
        return result;
    }

    public async Task<IReadOnlyList<AvailabilityRestrictionImpactItem>> GetRestrictionImpactAsync(
        string hotelId,
        string userId,
        AvailabilityRestrictionImpactRequest request,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var rooms = (request?.Rooms ?? new()).Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var selected = (request?.Plans ?? new()).Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (rooms.Count == 0 || selected.Count == 0 || rooms.Count > 100 || selected.Count > 100)
            throw new ArgumentException("Select valid room types and rate plans.");

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var permissions = await LoadAvailabilityPermissionsAsync(connection, hotelId, userId, cancellationToken);
        if (!(permissions.HasAction("RestrictionUpdate") || permissions.HasAction("RestrictionsUpdate") || permissions.HasAction("RateUpdate")))
            throw new UnauthorizedAccessException("You do not have permission to update restrictions.");
        var validation = await ValidateBulkRestrictionSelectionsAsync(connection, hotelId, selected, rooms, cancellationToken);
        if (validation != null) throw new ArgumentException(validation);
        var plans = await LoadPlansAsync(connection, hotelId, rooms, cancellationToken);
        return rooms.SelectMany(room => ExpandRestrictionPlans(plans, room, selected)
            .Select(x => new AvailabilityRestrictionImpactItem
            {
                CategoryId = room,
                PlanId = x.Plan.PlanId,
                PlanName = x.Plan.PlanName,
                AddedAsDerived = x.AddedAsDerived
            })).ToList();
    }

    public Task<AvailabilitySaveResult> SaveRestrictionAsync(
        string hotelId,
        string userId,
        string userName,
        string role,
        string ip,
        AvailabilityRestrictionSaveRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            return Task.FromResult(new AvailabilitySaveResult(false, "No restriction request was supplied."));

        return SaveBulkRestrictionAsync(
            hotelId, userId, userName, role, ip,
            new AvailabilityBulkRestrictionSaveRequest
            {
                CategoryId = request.CategoryId,
                PlanId = request.PlanId,
                RestrictionKey = request.RestrictionKey,
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                Value = request.Value,
                ConfirmDerivedUpdate = request.ConfirmDerivedUpdate,
                Days = new List<int> { 0, 1, 2, 3, 4, 5, 6 }
            },
            cancellationToken);
    }


    public async Task<IReadOnlyList<AvailabilityChangeLogItem>> GetAvailabilityChangeLogAsync(
        string hotelId,
        string categoryId,
        DateTime date,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var result = new List<AvailabilityChangeLogItem>();
        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(categoryId))
            return result;

        const string sql = @"
;WITH BaseLog AS
(
    SELECT LogID,DateFrom,Availability,IsSuccess,HttpStatus,UserId,Username,SystemName,IPAddress,
           LogDate,LogTime,CreatedOn,
           LTRIM(RTRIM(CONVERT(varchar(50),Availability))) AS AvailabilityText
    FROM dbo.AvailabilityUploadLogTB
    WHERE CONVERT(varchar(50),HotelID)=@hotel
      AND CONVERT(varchar(50),CategoryLocalId)=@category
      AND TRY_CONVERT(date,DateFrom)=@selectedDate
), Sequenced AS
(
    SELECT *,LAG(AvailabilityText) OVER
    (
        ORDER BY CASE WHEN CreatedOn IS NULL THEN 1 ELSE 0 END,CreatedOn ASC,LogID ASC
    ) AS PreviousAvailability
    FROM BaseLog
), ChangedOnly AS
(
    SELECT * FROM Sequenced
    WHERE PreviousAvailability IS NULL
       OR ISNULL(AvailabilityText,'')<>ISNULL(PreviousAvailability,'')
)
SELECT LogID,DateFrom,Availability,PreviousAvailability,IsSuccess,HttpStatus,UserId,Username,
       SystemName,IPAddress,LogDate,LogTime,CreatedOn
FROM ChangedOnly
ORDER BY CASE WHEN CreatedOn IS NULL THEN 1 ELSE 0 END,CreatedOn DESC,LogID DESC;";

        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId.Trim();
        command.Parameters.Add("@category", SqlDbType.VarChar, 50).Value = categoryId.Trim();
        command.Parameters.Add("@selectedDate", SqlDbType.Date).Value = date.Date;
        await connection.OpenAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new AvailabilityChangeLogItem
            {
                LogId = reader["LogID"] == DBNull.Value ? 0 : Convert.ToInt32(reader["LogID"], CultureInfo.InvariantCulture),
                DateFrom = FormatDbDate(reader["DateFrom"]),
                Availability = DbText(reader["Availability"]),
                PreviousAvailability = DbText(reader["PreviousAvailability"]),
                IsSuccess = ToBool(reader["IsSuccess"]),
                HttpStatus = DbText(reader["HttpStatus"]),
                UserId = DbText(reader["UserId"]),
                Username = DbText(reader["Username"]),
                SystemName = DbText(reader["SystemName"]),
                IpAddress = DbText(reader["IPAddress"]),
                LogDate = FormatDbDate(reader["LogDate"]),
                LogTime = FormatDbTime(reader["LogTime"]),
                CreatedOn = FormatDbDateTime(reader["CreatedOn"])
            });
        }
        return result;
    }

    // Read-only rate history for an individual Inventory rate cell.
    // Uses the existing RateUploadHistoryTB; no additional audit tables.
    public async Task<IReadOnlyList<AvailabilityRateChangeLogItem>> GetRateChangeLogAsync(
        string hotelId, string categoryId, string planId, DateTime date,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var result = new List<AvailabilityRateChangeLogItem>();
        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(categoryId)
            || string.IsNullOrWhiteSpace(planId))
            return result;

        // History is a timeline for the selected Inventory cell, not a snapshot
        // of the current override alone. When a bulk daily override applies:
        // - show Rate Plans changes made BEFORE the first applicable bulk update;
        // - show the bulk update and all subsequent dated rate edits;
        // - hide Rate Plans changes made AFTER the override started (they only
        //   change category_plan, not the explicitly overridden datesrates row).
        // If there is no applicable bulk event, preserve the existing behavior
        // for other dated overrides (manual/Yield). This is read-only.
        const string sql = @"
DECLARE @hasDatedRate bit = 0;
DECLARE @firstBulkAt datetime2(7) = NULL;
DECLARE @firstBulkId bigint = NULL;

-- Resolve whether the selected cell uses a dated override. The priority
-- matches the Availability grid's existing preference for uploadfrom 1/2/3.
SELECT TOP (1)
       @hasDatedRate = CASE
           WHEN TRY_CONVERT(int, dr.uploadfrom) IN (1, 2, 3) THEN 1
           WHEN TRY_CONVERT(decimal(18,4), dr.rate) IS NOT NULL
                AND cp.default_rate IS NOT NULL
                AND TRY_CONVERT(decimal(18,4), dr.rate) <> cp.default_rate THEN 1
           ELSE 0
       END
FROM dbo.datesrates AS dr
OUTER APPLY
(
    SELECT TOP (1) TRY_CONVERT(decimal(18,4), cp0.rate) AS default_rate
    FROM dbo.category_plan AS cp0
    WHERE cp0.hotel_id=dr.hotel_id
      AND CONVERT(nvarchar(100),cp0.category_id)=CONVERT(nvarchar(100),dr.category_id)
      AND CONVERT(nvarchar(50),cp0.localplanid)=CONVERT(nvarchar(50),dr.planid)
    ORDER BY cp0.id DESC
) AS cp
WHERE CONVERT(nvarchar(50),dr.hotel_id)=@hotel
  AND CONVERT(nvarchar(100),dr.category_id)=@category
  AND CONVERT(nvarchar(50),dr.planid)=@plan
  AND CONVERT(date,dr.[date])=@selectedDate
ORDER BY CASE WHEN TRY_CONVERT(int,dr.uploadfrom) IN (1,2,3) THEN 0 ELSE 1 END,
         CASE WHEN ISNULL(dr.upload,0)=0 THEN 0 ELSE 1 END;

-- The FIRST bulk change for this specific category, plan, date and weekday
-- marks when plan-default edits stopped affecting the selected daily rate.
-- Do not use the most recent bulk change: intervening plan-default changes
-- also did not affect this date. Use id as the timestamp tie-breaker.
IF @hasDatedRate=1
BEGIN
    SELECT TOP (1)
           @firstBulkAt = TRY_CONVERT(datetime2(7),b.created_at),
           @firstBulkId = b.id
    FROM dbo.RateUploadHistoryTB AS b
    WHERE CONVERT(nvarchar(50),b.hotel_id)=@hotel
      AND CONVERT(nvarchar(100),b.category_id)=@category
      AND CONVERT(nvarchar(50),b.plan_id)=@plan
      AND TRY_CONVERT(date,b.date_from)<=@selectedDate
      AND TRY_CONVERT(date,b.date_to)>=@selectedDate
      AND b.rate IS NOT NULL
      AND
      (
          UPPER(LTRIM(RTRIM(ISNULL(b.[source],N'')))) LIKE N'BULKRATEUPDATE%'
          OR UPPER(LTRIM(RTRIM(ISNULL(b.[source],N'')))) LIKE N'AVAILABILITY / BULKRATEUPDATE%'
      )
      AND (NULLIF(LTRIM(RTRIM(b.days_text)), '') IS NULL OR b.days_text='All'
           OR CHARINDEX(','+@day+',', ','+REPLACE(b.days_text,' ','')+',')>0
           OR CHARINDEX('/',b.days_text)>0)
    ORDER BY b.created_at ASC,b.id ASC;
END;

SELECT TOP (100) h.id, h.created_at, h.user_id, h.updated_by, h.pc, h.ip,
       h.date_from, h.date_to, h.base_rate_set, h.currency, h.rate, h.[source]
FROM dbo.RateUploadHistoryTB AS h
WHERE CONVERT(nvarchar(50),h.hotel_id)=@hotel
  AND CONVERT(nvarchar(100),h.category_id)=@category
  AND CONVERT(nvarchar(50),h.plan_id)=@plan
  AND TRY_CONVERT(date,h.date_from)<=@selectedDate
  AND TRY_CONVERT(date,h.date_to)>=@selectedDate
  AND h.rate IS NOT NULL
  AND (NULLIF(LTRIM(RTRIM(h.days_text)), '') IS NULL OR h.days_text='All'
       OR CHARINDEX(','+@day+',', ','+REPLACE(h.days_text,' ','')+',')>0
       OR CHARINDEX('/',h.days_text)>0)
  AND
  (
      @hasDatedRate=0
      OR UPPER(LTRIM(RTRIM(ISNULL(h.[source],N'')))) NOT LIKE N'RATEPLANS%'
      OR
      (
          -- For bulk-overridden dates, retain the earlier plan-rate history.
          -- Later plan-only edits cannot change this daily cell.
          @firstBulkId IS NOT NULL
          AND
          (
              TRY_CONVERT(datetime2(7),h.created_at)<@firstBulkAt
              OR (TRY_CONVERT(datetime2(7),h.created_at)=@firstBulkAt AND h.id<@firstBulkId)
          )
      )
  )
  -- Older plan saves sometimes wrote both a category_plan default and a
  -- matching datesrates row in the same audit batch. Present these as one
  -- event, retaining the plan-default history and suppressing only the
  -- redundant matching daily record. Real manual/bulk/Yield edits remain.
  AND NOT (
      h.[source] LIKE N'RatePlans / %'
      AND h.[source] NOT LIKE N'%PlanDefault'
      AND h.batch_id IS NOT NULL
      AND EXISTS
      (
          SELECT 1 FROM dbo.RateUploadHistoryTB AS d
          WHERE d.hotel_id=h.hotel_id AND d.batch_id=h.batch_id
            AND CONVERT(nvarchar(100),d.category_id)=CONVERT(nvarchar(100),h.category_id)
            AND CONVERT(nvarchar(50),d.plan_id)=CONVERT(nvarchar(50),h.plan_id)
            AND d.[source] LIKE N'RatePlans / %PlanDefault'
            AND TRY_CONVERT(decimal(18,4),d.rate)=TRY_CONVERT(decimal(18,4),h.rate)
            AND TRY_CONVERT(decimal(18,4),d.base_rate_set)=TRY_CONVERT(decimal(18,4),h.base_rate_set)
            AND TRY_CONVERT(date,d.date_from)<=TRY_CONVERT(date,h.date_from)
            AND TRY_CONVERT(date,d.date_to)>=TRY_CONVERT(date,h.date_to)
      )
  )
ORDER BY h.created_at DESC, h.id DESC;";
        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId.Trim();
        command.Parameters.Add("@category", SqlDbType.NVarChar, 100).Value = categoryId.Trim();
        command.Parameters.Add("@plan", SqlDbType.NVarChar, 50).Value = planId.Trim();
        command.Parameters.Add("@selectedDate", SqlDbType.Date).Value = date.Date;
        command.Parameters.Add("@day", SqlDbType.NVarChar, 3).Value = date.ToString("ddd", CultureInfo.InvariantCulture);
        await connection.OpenAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new AvailabilityRateChangeLogItem
            {
                LogId = reader["id"] == DBNull.Value ? 0 : Convert.ToInt64(reader["id"], CultureInfo.InvariantCulture),
                CreatedAt = FormatDbDateTime(reader["created_at"]),
                DateFrom = FormatDbDate(reader["date_from"]),
                DateTo = FormatDbDate(reader["date_to"]),
                UserId = DbText(reader["user_id"]),
                Username = DbText(reader["updated_by"]),
                Pc = DbText(reader["pc"]),
                IpAddress = DbText(reader["ip"]),
                Source = DbText(reader["source"]),
                Currency = DbText(reader["currency"]),
                Rate = reader["rate"] == DBNull.Value ? null : Convert.ToDecimal(reader["rate"], CultureInfo.InvariantCulture),
                BaseRate = reader["base_rate_set"] == DBNull.Value ? null : Convert.ToDecimal(reader["base_rate_set"], CultureInfo.InvariantCulture)
            });
        }
        return result;
    }

    // Uses the existing RestrictionUploadHistoryTB, including cell/range and bulk updates.
    // A strict whitelist prevents client-provided column names being inserted into SQL.
    public async Task<IReadOnlyList<AvailabilityRestrictionChangeLogItem>> GetRestrictionChangeLogAsync(
        string hotelId, string categoryId, string planId, string restrictionKey, DateTime date,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var columns = new Dictionary<string, (string Column, string Label, bool Boolean)>(StringComparer.OrdinalIgnoreCase)
        {
            ["min_stay_arrival"] = ("min_los", "Minimum stay on arrival", false),
            ["min_stay_through"] = ("min_stay_through", "Minimum stay through", false),
            ["max_stay"] = ("max_los", "Maximum stay", false),
            ["booking_cutoff"] = ("cutoff_days", "Booking cutoff", false),
            ["closed_to_arrival"] = ("closed_to_arrival", "Closed to arrival", true),
            ["closed_to_departure"] = ("closed_to_departure", "Closed to departure", true),
            ["stop_sell"] = ("stop_sell", "Stop sell", true)
        };
        if (!columns.TryGetValue(restrictionKey ?? string.Empty, out var restriction) ||
            string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(categoryId) ||
            string.IsNullOrWhiteSpace(planId))
            return Array.Empty<AvailabilityRestrictionChangeLogItem>();

        // Column is selected from the constant dictionary above, never from user input.
        var sql = $@"
SELECT TOP (100) created_at, updated_by, pc, ip, date_from, date_to, days_text,
       [{restriction.Column}] AS changed_value, ISNULL(clear_all,0) AS cleared
FROM dbo.RestrictionUploadHistoryTB
WHERE CONVERT(nvarchar(50),hotel_id)=@hotel
  AND CONVERT(nvarchar(100),category_id)=@category
  AND CONVERT(nvarchar(50),plan_id)=@plan
  AND TRY_CONVERT(date,date_from)<=@selected
  AND TRY_CONVERT(date,date_to)>=@selected
  AND ([{restriction.Column}] IS NOT NULL OR ISNULL(clear_all,0)=1)
  AND (NULLIF(LTRIM(RTRIM(days_text)), '') IS NULL OR days_text='All'
       OR CHARINDEX(','+@day+',', ','+REPLACE(days_text,' ','')+',')>0 OR CHARINDEX('/',days_text)>0)
ORDER BY created_at DESC;";
        var rows = new List<AvailabilityRestrictionChangeLogItem>();
        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId.Trim();
        command.Parameters.Add("@category", SqlDbType.NVarChar, 100).Value = categoryId.Trim();
        command.Parameters.Add("@plan", SqlDbType.NVarChar, 50).Value = planId.Trim();
        command.Parameters.Add("@selected", SqlDbType.Date).Value = date.Date;
        command.Parameters.Add("@day", SqlDbType.NVarChar, 3).Value = date.ToString("ddd", CultureInfo.InvariantCulture);
        await connection.OpenAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var cleared = reader["cleared"] != DBNull.Value && Convert.ToBoolean(reader["cleared"], CultureInfo.InvariantCulture);
            var rawValue = reader["changed_value"];
            var value = cleared ? "Restrictions cleared"
                : rawValue == DBNull.Value ? "Default"
                : restriction.Column == "cutoff_days" && Convert.ToInt32(rawValue, CultureInfo.InvariantCulture) == -1
                    ? "Plan default"
                : restriction.Boolean ? (Convert.ToBoolean(rawValue, CultureInfo.InvariantCulture) ? "Closed" : "Open")
                : DbText(rawValue) + (restriction.Column == "cutoff_days" ? " days" : " nights");
            rows.Add(new AvailabilityRestrictionChangeLogItem
            {
                CreatedAt = FormatDbDateTime(reader["created_at"]),
                DateFrom = FormatDbDate(reader["date_from"]),
                DateTo = FormatDbDate(reader["date_to"]),
                Username = DbText(reader["updated_by"]),
                Pc = DbText(reader["pc"]),
                IpAddress = DbText(reader["ip"]),
                Restriction = restriction.Label,
                Value = value,
                DaysText = DbText(reader["days_text"])
            });
        }
        return rows;
    }

    public async Task<AvailabilityBulkRatePreviewResult> PreviewBulkRateAsync(
        string hotelId,
        string userId,
        AvailabilityBulkRateRequest request,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        if (request == null || string.IsNullOrWhiteSpace(request.CategoryId) || string.IsNullOrWhiteSpace(request.PlanId))
            return new(false, "Category and rate plan are required.", new());
        if (request.BaseRate <= 0m)
            return new(false, "Enter a valid Base Rate.", new());

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var permissions = await LoadAvailabilityPermissionsAsync(connection, hotelId, userId, cancellationToken);
        if (!permissions.HasAction("BulkRateUpdate"))
            return new(false, "You do not have permission to bulk update rates.", new());

        var hotelBaseRate = await GetHotelBaseRateAsync(connection, hotelId, cancellationToken);
        if (hotelBaseRate > 0m && request.BaseRate < hotelBaseRate)
            return new(false, $"Base Rate cannot be less than the hotel base rate {hotelBaseRate:0.00}.", new());

        var plans = await LoadPlansAsync(connection, hotelId, new[] { request.CategoryId.Trim() }, cancellationToken);
        var selected = plans.FirstOrDefault(x => x.PlanId.Equals(request.PlanId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (selected == null)
            return new(false, "The selected rate plan was not found.", new());

        var allowDerived = await IsDerivedRateEditingAllowedAsync(connection, hotelId, permissions.MenuId, cancellationToken);
        if (selected.IsDerived && !allowDerived)
            return new(false, $"{selected.PlanName} is a derived rate plan and is read-only for this hotel.", new());

        // Only the entered Base Rate has a minimum. Calculated simple/derived
        // rates may legitimately be lower due to percentage/value discounts.
        var selectedFinalRate = Math.Round(ApplyAdjustment(request.BaseRate, selected.Adjustment, selected.ChangeType), 2, MidpointRounding.AwayFromZero);
        var affected = BuildAffectedRates(plans, selected, selectedFinalRate);
        var rows = affected.Select(x => new AvailabilityBulkRatePreviewRow
        {
            IsParent = x.Plan.PlanId.Equals(selected.PlanId, StringComparison.OrdinalIgnoreCase),
            PlanId = x.Plan.PlanId,
            PlanName = x.Plan.PlanName,
            Currency = x.Plan.Currency,
            ChangeType = IsValueType(x.Plan.ChangeType) ? "Value" : "Percentage",
            Adjustment = x.Plan.Adjustment,
            NewRate = Math.Round(x.Rate, 2, MidpointRounding.AwayFromZero)
        }).ToList();

        return new(true, string.Empty, rows);
    }

    public async Task<AvailabilitySaveResult> SaveBulkRatesAsync(
        string hotelId,
        string userId,
        string userName,
        string role,
        string ip,
        AvailabilityBulkRateRequest request,
        CancellationToken cancellationToken = default, string pcName = "")
    {
        EnsureConfigured();
        if (request == null)
            return new(false, "No bulk rate request was supplied.");
        if (string.IsNullOrWhiteSpace(request.CategoryId) || string.IsNullOrWhiteSpace(request.PlanId))
            return new(false, "Category and rate plan are required.");
        if (!TryDateRange(request.StartDate, request.EndDate, out var start, out var end))
            return new(false, "Invalid bulk rate date range.");
        if ((end - start).Days > 730)
            return new(false, "A bulk rate update is limited to 731 dates.");
        if (request.BaseRate <= 0m)
            return new(false, "Enter a valid Base Rate.");

        var daySet = NormalizeDays(request.Days);
        var today = _hotelClock.GetHotelToday(hotelId);
        var dates = EnumerateSelectedDates(start, end, daySet).Where(x => x >= today).ToList();
        if (dates.Count == 0)
            return new(false, "No future dates matched the selected weekdays.");

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var permissions = await LoadAvailabilityPermissionsAsync(connection, hotelId, userId, cancellationToken);
        if (!permissions.HasAction("BulkRateUpdate"))
            return new(false, "You do not have permission to bulk update rates.");

        var plans = await LoadPlansAsync(connection, hotelId, new[] { request.CategoryId.Trim() }, cancellationToken);
        var selected = plans.FirstOrDefault(x => x.PlanId.Equals(request.PlanId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (selected == null)
            return new(false, "The selected rate plan was not found.");

        var allowDerived = await IsDerivedRateEditingAllowedAsync(connection, hotelId, permissions.MenuId, cancellationToken);
        if (selected.IsDerived && !allowDerived)
            return new(false, $"{selected.PlanName} is a derived rate plan and is read-only for this hotel.");

        var hotelBaseRate = await GetHotelBaseRateAsync(connection, hotelId, cancellationToken);
        if (hotelBaseRate > 0m && request.BaseRate < hotelBaseRate)
            return new(false, $"Base Rate cannot be less than the hotel base rate {hotelBaseRate:0.00}.");
        // Validate only the Base Rate input, not the calculated selling rate.
        var selectedFinalRate = Math.Round(ApplyAdjustment(request.BaseRate, selected.Adjustment, selected.ChangeType), 2, MidpointRounding.AwayFromZero);

        var calculated = BuildAffectedRates(plans, selected, selectedFinalRate);
        var systemName = Environment.MachineName;
        var audit = RateAuditMetadata.Create(hotelId, "Availability", "BulkRateUpdate", userId, userName, ip, pcName);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await RateAuditContext.CaptureDailyAsync(connection, audit, dates.Min(), dates.Max(),
                cancellationToken, transaction, categoryIds: new[] { request.CategoryId.Trim() });
            foreach (var date in dates)
            {
                foreach (var item in calculated)
                {
                    await UpsertRateAsync(connection, transaction, hotelId, request.CategoryId.Trim(), item.Plan.PlanId,
                        date, item.Rate, request.BaseRate, userName, systemName, ip, cancellationToken, "BulkUpdate");
                }
            }
            // Save selected weekdays on the actual changed-rate log, not on a duplicate summary.
            string[] dayNames = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
            var daysText = daySet.Count == 7
                ? "All"
                : string.Join(",", daySet.OrderBy(x => x).Select(x => dayNames[x]));
            await RateAuditContext.WriteDailyAsync(connection, audit, dates.Min(), dates.Max(),
                cancellationToken, transaction, categoryIds: new[] { request.CategoryId.Trim() },
                selectedDaysText: daysText);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _logger.LogWarning(ex, "Bulk rate save failed for hotel {HotelId}.", hotelId);
            return new(false, ex.Message);
        }

        _channelSyncQueue.Queue(new AvailabilityChannelSyncJob(
            AvailabilityChannelSyncKind.Rates, hotelId, dates.Min(), dates.Max(),
            calculated.Select(x => x.Plan.PlanId).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            new[] { request.CategoryId.Trim() }, audit));

        return new(true, $"Rates saved for {dates.Count} day(s) and queued for channel upload.", dates.Count);
    }

    public async Task<AvailabilityRestrictionRangeResult> LoadRestrictionRangeAsync(
        string hotelId,
        string userId,
        AvailabilityRestrictionRangeRequest request,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        if (request == null || string.IsNullOrWhiteSpace(request.CategoryId) || string.IsNullOrWhiteSpace(request.PlanId))
            return new(false, "Category and plan are required.", new(), new());
        if (!TryDateRange(request.StartDate, request.EndDate, out var start, out var end))
            return new(false, "Invalid date range.", new(), new());
        // Restriction expansion is a hot path. Reuse the short-lived permission/config
        // cache populated by the grid and fetch only the selected category + plan in a
        // single SQL round trip instead of loading every rate plan for the category.
        var permissions = await LoadAvailabilityPermissionsCachedAsync(
            hotelId, userId, cancellationToken);
        var metadata = await LoadGridMetadataCachedAsync(
            hotelId, permissions.MenuId, cancellationToken);
        var features = metadata.Features;
        if (features.Count == 0)
            return new(false, "No restriction feature is enabled for this hotel.", new(), new());

        var restrictionCacheKey = RestrictionRangeCacheKey(
            hotelId, request.CategoryId.Trim(), request.PlanId.Trim(), start, end, RestrictionRevision(hotelId));

        RestrictionPlanRangeData? planRange = null;
        if (!_cache.TryGetValue<RestrictionPlanRangeData>(restrictionCacheKey, out planRange) || planRange == null)
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            planRange = await LoadRestrictionPlanRangeAsync(
                connection,
                hotelId,
                request.CategoryId.Trim(),
                request.PlanId.Trim(),
                start,
                end,
                cancellationToken);
            _cache.Set(restrictionCacheKey, planRange, TimeSpan.FromSeconds(20));
        }

        var rates = planRange.Rates;
        var planCutoff = planRange.Cutoff;
        var hotelToday = _hotelClock.GetHotelToday(hotelId);
        var rows = new List<AvailabilityRestrictionRangeRow>();
        var minArrivalValues = new List<string>();
        var minThroughValues = new List<string>();
        var maxStayValues = new List<string>();
        var cutoffValues = new List<string>();
        var ctaValues = new List<string>();
        var ctdValues = new List<string>();
        var ssValues = new List<string>();
        var effectiveValues = new List<string>();

        // Dated custom cutoffs can close following days whose own cutoff_days
        // is NULL. Load only the small anchor history for this rate plan when
        // displaying restrictions, including anchors outside the visible range.
        var cutoffAnchors = new List<(DateTime Date, int Days)>();
        await using (var anchorConnection = new SqlConnection(_connectionString))
        await using (var anchorCommand = new SqlCommand(@"
SELECT [date],TRY_CONVERT(int,cutoff_days) AS Days
FROM dbo.datesrates
WHERE hotel_id=@hotel
  AND CONVERT(nvarchar(100),category_id)=@category
  AND CONVERT(nvarchar(50),planid)=@plan
  AND [date] BETWEEN DATEADD(DAY,-364,@start) AND @end
  AND TRY_CONVERT(int,cutoff_days) BETWEEN 1 AND 365
ORDER BY [date] DESC, ID DESC;", anchorConnection))
        {
            anchorCommand.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
            anchorCommand.Parameters.Add("@category", SqlDbType.NVarChar, 100).Value = request.CategoryId.Trim();
            anchorCommand.Parameters.Add("@plan", SqlDbType.NVarChar, 50).Value = request.PlanId.Trim();
            anchorCommand.Parameters.Add("@start", SqlDbType.Date).Value = start;
            anchorCommand.Parameters.Add("@end", SqlDbType.Date).Value = end;
            await anchorConnection.OpenAsync(cancellationToken);
            await using var anchorReader = await anchorCommand.ExecuteReaderAsync(cancellationToken);
            while (await anchorReader.ReadAsync(cancellationToken))
                cutoffAnchors.Add((Convert.ToDateTime(anchorReader["date"], CultureInfo.InvariantCulture).Date,
                    Convert.ToInt32(anchorReader["Days"], CultureInfo.InvariantCulture)));
        }

        for (var date = start; date <= end; date = date.AddDays(1))
        {
            rates.TryGetValue((request.CategoryId.Trim(), request.PlanId.Trim(), date), out var r);
            var minArrival = (r?.MinStayArrival ?? 1).ToString(CultureInfo.InvariantCulture);
            var minThrough = (r?.MinStayThrough ?? 1).ToString(CultureInfo.InvariantCulture);
            var maxStay = (r?.MaxStay ?? 0).ToString(CultureInfo.InvariantCulture);
            string cutoff;
            int effectiveCutoffDays;
            // Explicit 0 (Disabled) on this date always wins; otherwise the
            // newest overlapping custom cutoff from an earlier date applies.
            int? inheritedDays = null;
            if (r?.CutoffDays == null)
            {
                foreach (var anchor in cutoffAnchors)
                {
                    if (anchor.Date < date && date < anchor.Date.AddDays(anchor.Days))
                    {
                        inheritedDays = anchor.Days;
                        break;
                    }
                }
            }
            if (r?.CutoffDays != null)
            {
                cutoff = r.CutoffDays.Value == 0 ? "Disabled" : r.CutoffDays.Value + "d";
                effectiveCutoffDays = r.CutoffDays.Value;
            }
            else if (inheritedDays.HasValue)
            {
                cutoff = "Inherited " + inheritedDays.Value.ToString(CultureInfo.InvariantCulture) + "d";
                effectiveCutoffDays = inheritedDays.Value;
            }
            else if (planCutoff?.Enabled == true && planCutoff.Days.GetValueOrDefault() > 0)
            {
                cutoff = "Default " + planCutoff.Days!.Value.ToString(CultureInfo.InvariantCulture) + "d";
                effectiveCutoffDays = planCutoff.Days.Value;
            }
            else
            {
                cutoff = "Default Off";
                effectiveCutoffDays = 0;
            }
            var cutoffClosed = date >= hotelToday && effectiveCutoffDays > 0 && (date - hotelToday).Days < effectiveCutoffDays;
            // datesrates.stop_sell also stores cutoff-generated closures. Only
            // call it "manual Stop Sell" when the cutoff marker is absent.
            var manualStopSell = (r?.StopSell ?? false) && !(r?.CutoffStopSell ?? false);
            var cta = (r?.ClosedToArrival ?? false) ? "Closed" : "Open";
            var ctd = (r?.ClosedToDeparture ?? false) ? "Closed" : "Open";
            var ss = manualStopSell ? "Closed" : "Open";
            var effectiveSs = (manualStopSell || cutoffClosed || (r?.CutoffStopSell ?? false)) ? "Closed" : "Open";

            rows.Add(new AvailabilityRestrictionRangeRow
            {
                Date = date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                MinStayArrival = minArrival,
                MinStayThrough = minThrough,
                MaxStay = maxStay,
                BookingCutoff = cutoff,
                CutoffStatus = cutoffClosed ? "Closed" : "Open",
                ClosedToArrival = cta,
                ClosedToDeparture = ctd,
                StopSell = ss,
                EffectiveStopSell = effectiveSs
            });
            minArrivalValues.Add(minArrival); minThroughValues.Add(minThrough); maxStayValues.Add(maxStay);
            cutoffValues.Add(cutoff); ctaValues.Add(cta); ctdValues.Add(ctd); ssValues.Add(ss); effectiveValues.Add(effectiveSs);
        }

        var summary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["min_stay_arrival"] = SummarizeStrings(minArrivalValues),
            ["min_stay_through"] = SummarizeStrings(minThroughValues),
            ["max_stay"] = SummarizeStrings(maxStayValues),
            ["booking_cutoff"] = SummarizeStrings(cutoffValues),
            ["closed_to_arrival"] = SummarizeStrings(ctaValues),
            ["closed_to_departure"] = SummarizeStrings(ctdValues),
            ["stop_sell"] = SummarizeStrings(ssValues),
            ["effective_stop_sell"] = SummarizeStrings(effectiveValues)
        };
        return new(true, string.Empty, summary, rows);
    }

    public async Task<AvailabilitySaveResult> SaveBulkRestrictionAsync(
        string hotelId,
        string userId,
        string userName,
        string role,
        string ip,
        AvailabilityBulkRestrictionSaveRequest request,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        if (request == null)
            return new(false, "No bulk restriction request was supplied.");
        if (string.IsNullOrWhiteSpace(request.CategoryId) || string.IsNullOrWhiteSpace(request.PlanId))
            return new(false, "Category and rate plan are required.");
        if (!TryDateRange(request.StartDate, request.EndDate, out var start, out var end))
            return new(false, "Invalid restriction date range.");
        if ((end - start).Days > 730)
            return new(false, "A single restriction update is limited to 731 dates.");

        var definition = ResolveRestriction(request.RestrictionKey);
        if (definition == null)
            return new(false, "Unknown restriction.");

        object dbValue;
        int? intValue = null;
        bool? boolValue = null;
        if (definition.Value.IsBoolean)
        {
            if (!TryParseBoolean(request.Value, out var parsedBool))
                return new(false, "Select Open or Closed.");
            boolValue = parsedBool;
            dbValue = parsedBool;
        }
        else if (definition.Value.Key == "booking_cutoff")
        {
            var text = (request.Value ?? string.Empty).Trim();
            if (text.Equals("default", StringComparison.OrdinalIgnoreCase) || text.Equals("plandefault", StringComparison.OrdinalIgnoreCase))
            {
                dbValue = DBNull.Value;
            }
            else if (text.Equals("disabled", StringComparison.OrdinalIgnoreCase) || text.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                intValue = 0; dbValue = 0;
            }
            else if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cutoff) && cutoff >= 1 && cutoff <= 365)
            {
                intValue = cutoff; dbValue = cutoff;
            }
            else
            {
                return new(false, "Select Rate Plan Default, Disabled, or enter Booking Cutoff days from 1 to 365.");
            }
        }
        else
        {
            if (!int.TryParse(request.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt) ||
                parsedInt < definition.Value.Minimum || parsedInt > definition.Value.Maximum)
                return new(false, $"{definition.Value.Label} must be between {definition.Value.Minimum} and {definition.Value.Maximum}.");
            intValue = parsedInt;
            dbValue = parsedInt;
        }

        var daySet = NormalizeDays(request.Days);
        var today = _hotelClock.GetHotelToday(hotelId);
        var dates = EnumerateSelectedDates(start, end, daySet).Where(x => x >= today).ToList();
        if (dates.Count == 0)
            return new(false, "No future dates matched the selected weekdays.");

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var permissions = await LoadAvailabilityPermissionsAsync(connection, hotelId, userId, cancellationToken);
        var canUpdateRate = permissions.HasAction("RateUpdate");
        var canUpdateRestriction = permissions.HasAction("RestrictionUpdate") || permissions.HasAction("RestrictionsUpdate") || canUpdateRate;
        if (!canUpdateRestriction)
            return new(false, "You do not have permission to update restrictions.");
        var features = await LoadHotelRestrictionFeaturesAsync(connection, hotelId, permissions.MenuId, cancellationToken);
        if (!IsRestrictionFeatureEnabled(features, definition.Value.Key))
            return new(false, definition.Value.Label + " is not enabled for this hotel.");

        var categoryId = request.CategoryId.Trim();
        var plans = await LoadPlansAsync(connection, hotelId, new[] { categoryId }, cancellationToken);
        var targets = ExpandRestrictionPlans(plans, categoryId, new[] { request.PlanId.Trim() },
            includeDerived: request.ConfirmDerivedUpdate);
        var addedDerived = targets.Count(x => x.AddedAsDerived);
        if ((long)targets.Count * dates.Count > 250000L)
            return new(false, "Too many derived plan / date updates. Use smaller date ranges.");

        // Existing prices (including uploadfrom=0) are NEVER recalculated by a
        // restriction edit. New derived rows inherit their calculated daily parent price.
        var effectiveRates = await LoadRatesAsync(connection, hotelId, new[] { categoryId },
            dates.Min(), dates.Max(), cancellationToken, includeRestrictionDetails: false);
        ApplyEffectivePlanRates(plans, effectiveRates, dates.Min(), dates.Max());

        var systemName = Environment.MachineName;
        var cutoffSyncDays = definition.Value.Key == "booking_cutoff"
            ? Math.Max(1, intValue.GetValueOrDefault()) : 1;
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            foreach (var date in dates)
            {
                foreach (var target in targets)
                {
                var targetPlanId = target.Plan.PlanId;
                // Include the PREVIOUS custom range too: reducing 3 days to 1 or
                // disabling the cutoff must reopen dates the old rule had closed.
                if (definition.Value.Key == "booking_cutoff")
                {
                    await using var oldCutoffCommand = new SqlCommand(@"
SELECT MAX(TRY_CONVERT(int,cutoff_days))
FROM dbo.datesrates
WHERE hotel_id=@hotel
  AND CONVERT(nvarchar(100),category_id)=@category
  AND CONVERT(nvarchar(50),planid)=@plan
  AND [date]=@date;", connection, transaction);
                    oldCutoffCommand.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
                    oldCutoffCommand.Parameters.Add("@category", SqlDbType.NVarChar, 100).Value = request.CategoryId.Trim();
                    oldCutoffCommand.Parameters.Add("@plan", SqlDbType.NVarChar, 50).Value = targetPlanId;
                    oldCutoffCommand.Parameters.Add("@date", SqlDbType.Date).Value = date;
                    var oldValue = await oldCutoffCommand.ExecuteScalarAsync(cancellationToken);
                    if (oldValue is not null && oldValue != DBNull.Value)
                        cutoffSyncDays = Math.Max(cutoffSyncDays, Math.Clamp(Convert.ToInt32(oldValue, CultureInfo.InvariantCulture), 0, 365));
                }
                decimal? initialRate = null;
                decimal? initialBaseRate = null;
                if (target.Plan.IsDerived && effectiveRates.TryGetValue((categoryId, targetPlanId, date), out var price)
                    && price.IsSyntheticDefault)
                {
                    initialRate = price.Rate;
                    initialBaseRate = price.BaseRate;
                }
                await UpsertRestrictionAsync(connection, transaction, hotelId, categoryId, targetPlanId,
                    date, definition.Value.DbColumn, dbValue, definition.Value.IsBoolean, userName, systemName, ip,
                    initialRate, initialBaseRate, cancellationToken);

                if (definition.Value.Key == "booking_cutoff")
                {
                    await ApplyBookingCutoffStateAsync(connection, transaction, hotelId, request.CategoryId.Trim(), targetPlanId,
                        date, date, today, userName, cancellationToken);
                }
                else if (definition.Value.Key == "stop_sell")
                {
                    await ApplyManualStopSellStateAsync(connection, transaction, hotelId, request.CategoryId.Trim(), targetPlanId,
                        date, date, today, boolValue.GetValueOrDefault(), userName, cancellationToken);
                }
                }
            }
            // The restriction and its history are one atomic operation. Previously the
            // history insert happened after Commit and silently swallowed SQL errors,
            // leaving a saved restriction with no audit record.
            foreach (var target in targets)
            {
                await InsertRestrictionHistoryAsync(connection, transaction, hotelId, userId, userName, systemName, ip,
                    categoryId, target.Plan.PlanId, dates.Min(), dates.Max(), daySet,
                    definition.Value, intValue, boolValue,
                    definition.Value.Key == "booking_cutoff" && dbValue == DBNull.Value,
                    cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _logger.LogError(ex, "Restriction save and audit failed for hotel {HotelId}; both were rolled back.", hotelId);
            return new(false, "Restriction save failed; neither the change nor its history was committed. " + ex.Message);
        }

        // The selected date carries the custom rule; the following days may
        // have NULL cutoff_days but still need Stop Sell and Channex uploads.
        var syncThrough = dates.Max().AddDays(cutoffSyncDays - 1);
        _channelSyncQueue.Queue(new AvailabilityChannelSyncJob(
            AvailabilityChannelSyncKind.Restrictions, hotelId, dates.Min(), syncThrough,
            targets.Select(t => t.Plan.PlanId).ToArray(), new[] { categoryId }));

        InvalidateRestrictionRanges(hotelId);
        return new(true, $"{definition.Value.Label} saved for {dates.Count} day(s) across {targets.Count} plan(s) (including {addedDerived} derived). Channel upload queued.", dates.Count * targets.Count);
    }

    public async Task<BulkRestrictionUpdateModel> GetBulkRestrictionPageAsync(
        string hotelId,
        string hotelName,
        string userId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        hotelId = (hotelId ?? string.Empty).Trim();
        if (hotelId.Length == 0) throw new ArgumentException("Hotel is required.", nameof(hotelId));

        var model = new BulkRestrictionUpdateModel
        {
            HotelId = hotelId,
            HotelName = hotelName?.Trim() ?? string.Empty
        };

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var permissions = await LoadAvailabilityPermissionsAsync(connection, hotelId, userId, cancellationToken);
        model.CanUpdate = permissions.HasAction("RestrictionUpdate") ||
                          permissions.HasAction("RestrictionsUpdate") ||
                          permissions.HasAction("RateUpdate");

        const string sql = @"
SELECT CONVERT(nvarchar(50),localplanid) AS value,name AS text
FROM dbo.plans
WHERE hotel_id=@hotel AND ISNULL(inactive,0)=0
  AND NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(50),localplanid))), '') IS NOT NULL
ORDER BY name;

SELECT DISTINCT CONVERT(nvarchar(50),category_id) AS value,category AS text
FROM dbo.category_plan
WHERE hotel_id=@hotel
  AND category_id IS NOT NULL
  AND NULLIF(LTRIM(RTRIM(ISNULL(category,''))), '') IS NOT NULL
ORDER BY text;";

        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            model.PlanOptions.Add(new BulkRestrictionUpdateModel
            {
                Value = DbText(reader["value"]).Trim(),
                Text = DbText(reader["text"]).Trim()
            });
        }

        if (await reader.NextResultAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                model.RoomOptions.Add(new BulkRestrictionUpdateModel
                {
                    Value = DbText(reader["value"]).Trim(),
                    Text = DbText(reader["text"]).Trim()
                });
            }
        }

        model.EnabledRestrictionKeys.AddRange(new[]
        {
            "min_stay_arrival", "min_stay_through", "max_stay", "booking_cutoff",
            "closed_to_arrival", "closed_to_departure", "stop_sell"
        });
        return model;
    }

    public async Task<IReadOnlyList<BulkRestrictionUpdateModel>> PreviewBulkRestrictionsAsync(
        string hotelId,
        string userId,
        BulkRestrictionUpdateModel request,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        hotelId = (hotelId ?? string.Empty).Trim();
        var today = _hotelClock.GetHotelToday(hotelId);
        var validation = ValidateBulkRestrictionRequest(request, today, false, out var parsedRanges, out _);
        if (validation != null) throw new ArgumentException(validation);

        var plans = request.Plans.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var rooms = request.Rooms.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var previewCount = (long)parsedRanges.Count * plans.Count * rooms.Count;
        if (previewCount > 5000)
            throw new ArgumentException("The preview is too large. Reduce the number of separate ranges, room types or rate plans.");

        var planNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var planCutoffs = new Dictionary<string, (bool Enabled, int? Days)>(StringComparer.OrdinalIgnoreCase);
        var roomNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        await using (var connection = new SqlConnection(_connectionString))
        {
            await connection.OpenAsync(cancellationToken);
            var permissions = await LoadAvailabilityPermissionsAsync(connection, hotelId, userId, cancellationToken);
            var canUpdate = permissions.HasAction("RestrictionUpdate") || permissions.HasAction("RestrictionsUpdate") || permissions.HasAction("RateUpdate");
            if (!canUpdate) throw new ArgumentException("You do not have permission to update restrictions.");

            const string sql = @"
SELECT CONVERT(nvarchar(50),localplanid) AS localplanid,name,
       ISNULL(booking_cutoff_enabled,0) AS booking_cutoff_enabled,
       TRY_CONVERT(int,booking_cutoff_days) AS booking_cutoff_days
FROM dbo.plans
WHERE hotel_id=@hotel AND ISNULL(inactive,0)=0;

SELECT DISTINCT CONVERT(nvarchar(50),category_id) AS category_id,category
FROM dbo.category_plan
WHERE hotel_id=@hotel;";
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
            command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = DbText(reader["localplanid"]).Trim();
                if (id.Length == 0) continue;
                planNames[id] = DbText(reader["name"]).Trim();
                planCutoffs[id] = (
                    reader["booking_cutoff_enabled"] != DBNull.Value && Convert.ToBoolean(reader["booking_cutoff_enabled"], CultureInfo.InvariantCulture),
                    ToNullableInt(reader["booking_cutoff_days"]));
            }
            if (await reader.NextResultAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    var id = DbText(reader["category_id"]).Trim();
                    if (id.Length > 0) roomNames[id] = DbText(reader["category"]).Trim();
                }
            }
        }

        var clearAll = request.ClearAll;
        var cutoffMode = clearAll ? "Disabled" : NormalizeBulkCutoffMode(request.CutoffMode);
        var minArrivalText = clearAll ? "1 (Clear)" : request.MinStayArrival?.ToString(CultureInfo.InvariantCulture) ?? "No Change";
        var minThroughText = clearAll ? "1 (Clear)" : request.MinStayThrough?.ToString(CultureInfo.InvariantCulture) ?? "No Change";
        var maxStayText = clearAll ? "0 (Clear)" : request.MaxStay?.ToString(CultureInfo.InvariantCulture) ?? "No Change";
        var ctaText = clearAll ? "Allowed" : BulkStatusPreview(request.ClosedToArrivalStatus, "Closed", "Allowed");
        var ctdText = clearAll ? "Allowed" : BulkStatusPreview(request.ClosedToDepartureStatus, "Closed", "Allowed");
        var stopSellText = clearAll ? "Open" : BulkStatusPreview(request.SellingStatus, "Closed", "Open");

        // Preview the SAME checkbox-controlled parent/descendant scope that Save applies.
        await using var impactConnection = new SqlConnection(_connectionString);
        await impactConnection.OpenAsync(cancellationToken);
        var availablePlans = await LoadPlansAsync(impactConnection, hotelId, rooms, cancellationToken);
        var previewTargets = rooms.ToDictionary(room => room,
            room => ExpandRestrictionPlans(availablePlans, room, plans,
                includeDerived: request.ConfirmDerivedUpdate), StringComparer.OrdinalIgnoreCase);
        var affectedCombinations = previewTargets.Values.Sum(x => x.Count);
        if ((long)parsedRanges.Count * affectedCombinations > 5000L)
            throw new ArgumentException("The preview includes too many derived plans. Reduce the date ranges, room types or plans.");
        var rows = new List<BulkRestrictionUpdateModel>(Math.Max(1, parsedRanges.Count * affectedCombinations));
        for (var i = 0; i < parsedRanges.Count; i++)
        {
            var range = parsedRanges[i];
            var rangeText = range.Start.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) + " - " +
                            range.End.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

            foreach (var roomId in rooms)
            {
                var roomText = roomNames.TryGetValue(roomId, out var roomName) && roomName.Length > 0 ? roomName : roomId;
                foreach (var target in previewTargets[roomId])
                {
                    var planId = target.Plan.PlanId;
                    var planText = (planNames.TryGetValue(planId, out var planName) && planName.Length > 0 ? planName : planId)
                        + (target.AddedAsDerived ? " (derived, included automatically)" : string.Empty);
                    var cutoffText = cutoffMode switch
                    {
                        "None" => "No Change",
                        "Disabled" => "Disabled",
                        "Custom" => request.Cutoff.HasValue ? request.Cutoff.Value.ToString(CultureInfo.InvariantCulture) + " day(s)" : "Custom",
                        "PlanDefault" => planCutoffs.TryGetValue(planId, out var config) && config.Enabled && config.Days.GetValueOrDefault() > 0
                            ? "Plan Default (" + config.Days!.Value.ToString(CultureInfo.InvariantCulture) + "d)"
                            : "Plan Default (Off)",
                        _ => "No Change"
                    };

                    rows.Add(new BulkRestrictionUpdateModel
                    {
                        DateRangeText = rangeText,
                        RoomTypeText = roomText,
                        PlanText = planText,
                        MinStayArrivalText = minArrivalText,
                        MinStayThroughText = minThroughText,
                        MaxStayText = maxStayText,
                        CutoffText = cutoffText,
                        ClosedToArrivalText = ctaText,
                        ClosedToDepartureText = ctdText,
                        StopSellText = stopSellText
                    });
                }
            }
        }

        return rows;
    }

    public async Task<AvailabilitySaveResult> SaveBulkRestrictionsAsync(
        string hotelId,
        string userId,
        string userName,
        string role,
        string ip,
        BulkRestrictionUpdateModel request,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        hotelId = (hotelId ?? string.Empty).Trim();
        var today = _hotelClock.GetHotelToday(hotelId);
        var validation = ValidateBulkRestrictionRequest(request, today, true, out var parsedRanges, out var daySet);
        if (validation != null) return new(false, validation);

        var planIds = request.Plans.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var roomIds = request.Rooms.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var selectedDates = new SortedSet<DateTime>();
        foreach (var range in parsedRanges)
        {
            foreach (var date in EnumerateSelectedDates(range.Start, range.End, daySet))
                if (date >= today) selectedDates.Add(date);
        }
        if (selectedDates.Count == 0)
            return new(false, "No future dates matched the selected date ranges and weekdays.");

        var rowCount = (long)selectedDates.Count * planIds.Count * roomIds.Count;
        if (rowCount > 250000)
            return new(false, "This update is too large for one request. Split it into smaller date ranges or fewer room/rate-plan selections.");

        var clearAll = request.ClearAll;
        var cutoffMode = clearAll ? "Disabled" : NormalizeBulkCutoffMode(request.CutoffMode);
        var updateMinArrival = clearAll || request.MinStayArrival.HasValue;
        var minArrival = clearAll ? 1 : request.MinStayArrival;
        var updateMinThrough = clearAll || request.MinStayThrough.HasValue;
        var minThrough = clearAll ? 1 : request.MinStayThrough;
        var updateMaxStay = clearAll || request.MaxStay.HasValue;
        var maxStay = clearAll ? 0 : request.MaxStay;
        var updateCutoff = clearAll || !cutoffMode.Equals("None", StringComparison.OrdinalIgnoreCase);
        int? cutoffDays = clearAll || cutoffMode.Equals("Disabled", StringComparison.OrdinalIgnoreCase)
            ? 0
            : cutoffMode.Equals("Custom", StringComparison.OrdinalIgnoreCase) ? request.Cutoff : null;
        bool updateCta;
        bool? cta;
        bool updateCtd;
        bool? ctd;
        bool updateStopSell;
        bool? stopSell;
        if (clearAll)
        {
            updateCta = true;
            cta = false;
            updateCtd = true;
            ctd = false;
            updateStopSell = true;
            stopSell = false;
        }
        else
        {
            cta = ParseBulkStatus(request.ClosedToArrivalStatus, out updateCta);
            ctd = ParseBulkStatus(request.ClosedToDepartureStatus, out updateCtd);
            stopSell = ParseBulkStatus(request.SellingStatus, out updateStopSell);
        }

        var systemName = Environment.MachineName;
        var batchId = Guid.NewGuid();
        DataTable data; // Built after expanding and validating parent/derived plans.

        await TryInsertBulkRestrictionActionLogAsync(
            hotelId, userId, userName, systemName, ip,
            "Restrictions_Attempt", BuildBulkRestrictionLogDescription(request, batchId), cancellationToken);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var permissions = await LoadAvailabilityPermissionsAsync(connection, hotelId, userId, cancellationToken);
        var canUpdateRestriction = permissions.HasAction("RestrictionUpdate") ||
                                   permissions.HasAction("RestrictionsUpdate") ||
                                   permissions.HasAction("RateUpdate");
        if (!canUpdateRestriction)
            return new(false, "You do not have permission to update restrictions.");

        var selectionError = await ValidateBulkRestrictionSelectionsAsync(
            connection, hotelId, planIds, roomIds, cancellationToken);
        if (selectionError != null) return new(false, selectionError);

        var categoryPlans = await LoadPlansAsync(connection, hotelId, roomIds, cancellationToken);
        var allTargets = roomIds.ToDictionary(room => room,
            room => ExpandRestrictionPlans(categoryPlans, room, planIds,
                includeDerived: request.ConfirmDerivedUpdate), StringComparer.OrdinalIgnoreCase);
        var addedDerived = allTargets.Values.SelectMany(x => x).Count(x => x.AddedAsDerived);
        var effectiveRows = (long)selectedDates.Count * allTargets.Values.Sum(x => x.Count);
        if (effectiveRows > 250000L)
            return new(false, "This update exceeds 250,000 parent/derived/date rows. Split it into smaller ranges.");
        var effectiveRates = await LoadRatesAsync(connection, hotelId, roomIds,
            selectedDates.First(), selectedDates.Last(), cancellationToken, includeRestrictionDetails: false);
        ApplyEffectivePlanRates(categoryPlans, effectiveRates, selectedDates.First(), selectedDates.Last());

        data = BuildBulkRestrictionTable();
        foreach (var date in selectedDates)
        foreach (var roomId in roomIds)
        foreach (var target in allTargets[roomId])
        {
            var row = data.NewRow();
            row["hotel_id"] = hotelId;
            row["date"] = date;
            row["category_id"] = roomId;
            row["planid"] = target.Plan.PlanId;
            SetNullable(row, "min_los", minArrival);
            SetNullable(row, "min_stay_through", minThrough);
            SetNullable(row, "max_los", maxStay);
            SetNullable(row, "cutoff_days", cutoffDays);
            SetNullable(row, "closed_to_arrival", cta);
            SetNullable(row, "closed_to_departure", ctd);
            SetNullable(row, "stop_sell", stopSell);
            row["update_min_los"] = updateMinArrival;
            row["update_min_stay_through"] = updateMinThrough;
            row["update_max_los"] = updateMaxStay;
            row["update_cutoff_days"] = updateCutoff;
            row["update_closed_to_arrival"] = updateCta;
            row["update_closed_to_departure"] = updateCtd;
            row["update_stop_sell"] = updateStopSell;
            row["username"] = userName ?? string.Empty;
            row["systemName"] = systemName;
            row["ip"] = ip ?? string.Empty;
            if (target.Plan.IsDerived && effectiveRates.TryGetValue((roomId, target.Plan.PlanId, date), out var price)
                && price.IsSyntheticDefault)
            {
                row["initial_rate"] = price.Rate;
                row["initial_baserate"] = price.BaseRate;
            }
            data.Rows.Add(row);
        }

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var mergeCounts = (Updated: 0, Inserted: 0);
        var cutoffSyncDays = updateCutoff ? Math.Max(1, cutoffDays.GetValueOrDefault()) : 1;
        try
        {
            await CreateBulkRestrictionTempTablesAsync(connection, transaction, cancellationToken);
            await BulkCopyRestrictionRowsAsync(connection, transaction, data, cancellationToken);
            if (updateCutoff)
            {
                await using var oldCutoffCommand = new SqlCommand(@"
SELECT MAX(TRY_CONVERT(int,dr.cutoff_days))
FROM dbo.datesrates dr
INNER JOIN #BulkRestrictionRows R
 ON R.hotel_id=dr.hotel_id
 AND R.category_id=CONVERT(nvarchar(50),dr.category_id)
 AND R.planid=CONVERT(nvarchar(50),dr.planid)
 AND dr.[date]>=R.[date] AND dr.[date]<DATEADD(day,1,R.[date])
WHERE R.update_cutoff_days=1;", connection, transaction);
                var oldValue = await oldCutoffCommand.ExecuteScalarAsync(cancellationToken);
                if (oldValue is not null && oldValue != DBNull.Value)
                    cutoffSyncDays = Math.Max(cutoffSyncDays, Math.Clamp(Convert.ToInt32(oldValue, CultureInfo.InvariantCulture), 0, 365));
            }
            mergeCounts = await MergeBulkRestrictionRowsAsync(connection, transaction, today, cancellationToken);
            await InsertBulkRestrictionHistoryAsync(
                connection, transaction, hotelId, userId, userName, systemName, ip,
                request, allTargets, parsedRanges, daySet, batchId,
                updateMinArrival, minArrival, updateMinThrough, minThrough,
                updateMaxStay, maxStay, updateCutoff, cutoffDays,
                updateCta, cta, updateCtd, ctd, updateStopSell, stopSell,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _logger.LogWarning(ex, "Bulk restriction save failed for hotel {HotelId}.", hotelId);
            await TryInsertBulkRestrictionActionLogAsync(
                hotelId, userId, userName, systemName, ip,
                "Restrictions_Failed", $"Batch={batchId} | {ex.GetType().Name}: {ex.Message}", CancellationToken.None);
            return new(false, ex.Message);
        }

        InvalidateRestrictionRanges(hotelId);

        var minSelectedDate = selectedDates.First();
        var maxSelectedDate = selectedDates.Last();

        // Queue each room with only the plans actually configured/updated in that room.
        // A single cross-room plan union could queue nonexistent room/plan combinations.
        foreach (var roomId in roomIds)
        {
            _channelSyncQueue.Queue(new AvailabilityChannelSyncJob(
                AvailabilityChannelSyncKind.Restrictions,
                hotelId,
                minSelectedDate,
                maxSelectedDate.AddDays(cutoffSyncDays - 1),
                allTargets[roomId].Select(x => x.Plan.PlanId).ToArray(),
                new[] { roomId }));
        }

        await TryInsertBulkRestrictionActionLogAsync(
            hotelId, userId, userName, systemName, ip,
            "Restrictions_Saved", $"Batch={batchId} | Rows={data.Rows.Count} | DerivedPairs={addedDerived} | Updated={mergeCounts.Updated} | Inserted={mergeCounts.Inserted} | Range={minSelectedDate:yyyy-MM-dd}->{maxSelectedDate:yyyy-MM-dd}", cancellationToken);

        return new(true, $"Saved {data.Rows.Count:N0} restriction row(s) across parent and derived plans ({addedDerived} additional derived plan/room combinations). Updated={mergeCounts.Updated:N0}, Inserted={mergeCounts.Inserted:N0}. Channel upload queued.", data.Rows.Count);
    }

    // Read current restrictions, not historical upload batches. Group consecutive
    // dates with the same value for each room/plan/restriction independently.
    public async Task<AppliedRestrictionPage> GetAppliedRestrictionsAsync(
        string hotelId, string? search, string? restrictionKey, int page, int pageSize,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        hotelId = (hotelId ?? string.Empty).Trim();
        if (hotelId.Length == 0) throw new ArgumentException("Hotel is required.", nameof(hotelId));
        page = Math.Clamp(page, 1, 1000000);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var today = _hotelClock.GetHotelToday(hotelId).Date;
        const string sql = @"
;WITH Ranked AS
(
    SELECT LTRIM(RTRIM(CONVERT(nvarchar(100),dr.category_id))) AS category_id,
           LTRIM(RTRIM(CONVERT(nvarchar(50),dr.planid))) AS plan_id,
           TRY_CONVERT(date,dr.[date]) AS stay_date,
           TRY_CONVERT(int,dr.min_los) AS min_los,
           TRY_CONVERT(int,dr.min_stay_through) AS min_through,
           TRY_CONVERT(int,dr.max_los) AS max_los,
           TRY_CONVERT(int,dr.cutoff_days) AS cutoff_days,
           ISNULL(TRY_CONVERT(int,dr.closed_to_arrival),0) AS cta,
           ISNULL(TRY_CONVERT(int,dr.closed_to_departure),0) AS ctd,
           CASE WHEN ISNULL(TRY_CONVERT(int,dr.stop_sell),0)=1 AND ISNULL(TRY_CONVERT(int,dr.cutoff_stop_sell),0)=0 THEN 1 ELSE 0 END AS manual_stop_sell,
           ROW_NUMBER() OVER
           (PARTITION BY LTRIM(RTRIM(CONVERT(nvarchar(100),dr.category_id))),
                         LTRIM(RTRIM(CONVERT(nvarchar(50),dr.planid))),TRY_CONVERT(date,dr.[date])
            ORDER BY CASE WHEN TRY_CONVERT(int,dr.uploadfrom) IN (1,2,3)
                          OR NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(50),dr.yeildruleid))),N'') IS NOT NULL
                          THEN 0 ELSE 1 END,
                     CASE WHEN ISNULL(TRY_CONVERT(int,dr.upload),0)=0 THEN 0 ELSE 1 END,dr.ID DESC) AS rn
    FROM dbo.datesrates dr
    WHERE dr.hotel_id=@hotel AND TRY_CONVERT(date,dr.[date])>=@today
), ActiveValues AS
(
    SELECT r.category_id,r.plan_id,r.stay_date,v.rule_key,v.rule_value
    FROM Ranked r
    CROSS APPLY (VALUES
       ('min_stay_arrival',CASE WHEN r.min_los>1 THEN r.min_los END),
       ('min_stay_through',CASE WHEN r.min_through>1 THEN r.min_through END),
       ('max_stay',CASE WHEN r.max_los>0 THEN r.max_los END),
       ('booking_cutoff',CASE WHEN r.cutoff_days BETWEEN 0 AND 365 THEN r.cutoff_days END),
       ('closed_to_arrival',CASE WHEN r.cta=1 THEN 1 END),
       ('closed_to_departure',CASE WHEN r.ctd=1 THEN 1 END),
       ('stop_sell',CASE WHEN r.manual_stop_sell=1 THEN 1 END)
    ) v(rule_key,rule_value)
    WHERE r.rn=1 AND v.rule_value IS NOT NULL
      AND (@kind=N'' OR v.rule_key=@kind)
), Islands AS
(
    SELECT *,DATEDIFF(day,CONVERT(date,'19000101'),stay_date)-
           ROW_NUMBER() OVER(PARTITION BY category_id,plan_id,rule_key,rule_value ORDER BY stay_date) AS grp
    FROM ActiveValues
), Ranges AS
(
    SELECT category_id,plan_id,rule_key,rule_value,MIN(stay_date) AS date_from,MAX(stay_date) AS date_to
    FROM Islands
    GROUP BY category_id,plan_id,rule_key,rule_value,grp
), DatedRestrictions AS
(
SELECT r.category_id,r.plan_id,cp.category AS room_name,p.name AS plan_name,
       r.rule_key,r.rule_value,r.date_from,r.date_to,CAST(0 AS bit) AS is_plan_default
FROM Ranges r
CROSS APPLY (SELECT TOP (1) CONVERT(nvarchar(4000),cp.category) AS category FROM dbo.category_plan cp
             WHERE cp.hotel_id=@hotel AND LTRIM(RTRIM(CONVERT(nvarchar(100),cp.category_id)))=r.category_id
               AND LTRIM(RTRIM(CONVERT(nvarchar(50),cp.localplanid)))=r.plan_id ORDER BY cp.ID DESC) cp
CROSS APPLY (SELECT TOP (1) CONVERT(nvarchar(4000),p.name) AS name FROM dbo.plans p
             WHERE p.hotel_id=@hotel AND LTRIM(RTRIM(CONVERT(nvarchar(50),p.localplanid)))=r.plan_id
               AND ISNULL(TRY_CONVERT(int,p.inactive),0)=0 ORDER BY p.id DESC) p
WHERE @search=N'' OR CHARINDEX(@search,ISNULL(cp.category,N''))>0
   OR CHARINDEX(@search,ISNULL(p.name,N''))>0
), RankedPlans AS
(
    SELECT LTRIM(RTRIM(CONVERT(nvarchar(50),p.localplanid))) AS plan_id,
           CONVERT(nvarchar(4000),p.name) AS plan_name,
           ISNULL(TRY_CONVERT(int,p.inactive),0) AS inactive,
           ISNULL(TRY_CONVERT(int,p.booking_cutoff_enabled),0) AS cutoff_enabled,
           TRY_CONVERT(int,p.booking_cutoff_days) AS cutoff_days,
           ROW_NUMBER() OVER(PARTITION BY LTRIM(RTRIM(CONVERT(nvarchar(50),p.localplanid))) ORDER BY p.id DESC) AS rn
    FROM dbo.plans p
    WHERE p.hotel_id=@hotel
), AllRestrictions AS
(
    SELECT category_id,plan_id,room_name,plan_name,rule_key,rule_value,date_from,date_to,is_plan_default
    FROM DatedRestrictions
    UNION ALL
    SELECT CAST(N'' AS nvarchar(100)),p.plan_id,N'All linked room types',p.plan_name,
           'booking_cutoff',p.cutoff_days,CAST(NULL AS date),CAST(NULL AS date),CAST(1 AS bit)
    FROM RankedPlans p
    WHERE p.rn=1 AND p.inactive=0 AND p.cutoff_enabled=1 AND p.cutoff_days BETWEEN 1 AND 365
      AND NULLIF(p.plan_id,N'') IS NOT NULL
      AND (@kind=N'' OR @kind=N'booking_cutoff')
      AND (@search=N'' OR CHARINDEX(@search,ISNULL(p.plan_name,N''))>0
           OR EXISTS (SELECT 1 FROM dbo.category_plan cp WHERE cp.hotel_id=@hotel
                      AND LTRIM(RTRIM(CONVERT(nvarchar(50),cp.localplanid)))=p.plan_id
                      AND CHARINDEX(@search,ISNULL(CONVERT(nvarchar(4000),cp.category),N''))>0))
)
SELECT category_id,plan_id,room_name,plan_name,rule_key,rule_value,date_from,date_to,is_plan_default,
       COUNT(*) OVER() AS total
FROM AllRestrictions
ORDER BY is_plan_default DESC,date_from,room_name,plan_name,rule_key,date_to,category_id,plan_id,rule_value
OFFSET @offset ROWS FETCH NEXT @size ROWS ONLY;";
        var rows = new List<AppliedRestrictionRow>();
        var total = 0;
        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
        command.Parameters.Add("@today", SqlDbType.Date).Value = today;
        command.Parameters.Add("@search", SqlDbType.NVarChar, 200).Value = (search ?? string.Empty).Trim();
        command.Parameters.Add("@kind", SqlDbType.NVarChar, 50).Value = (restrictionKey ?? string.Empty).Trim();
        command.Parameters.Add("@offset", SqlDbType.Int).Value = (page - 1) * pageSize;
        command.Parameters.Add("@size", SqlDbType.Int).Value = pageSize;
        await connection.OpenAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            total = Convert.ToInt32(reader["total"], CultureInfo.InvariantCulture);
            rows.Add(new AppliedRestrictionRow(
                DbText(reader["category_id"]).Trim(), DbText(reader["plan_id"]).Trim(),
                DbText(reader["room_name"]).Trim(), DbText(reader["plan_name"]).Trim(),
                DbText(reader["rule_key"]), Convert.ToInt32(reader["rule_value"], CultureInfo.InvariantCulture),
                reader["date_from"] == DBNull.Value ? string.Empty : Convert.ToDateTime(reader["date_from"], CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                reader["date_to"] == DBNull.Value ? string.Empty : Convert.ToDateTime(reader["date_to"], CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Convert.ToBoolean(reader["is_plan_default"], CultureInfo.InvariantCulture)));
        }
        return new AppliedRestrictionPage(total, rows);
    }

    public async Task<BulkRestrictionUpdateModel> GetBulkRestrictionHistoryAsync(
        string hotelId,
        string? search,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        hotelId = (hotelId ?? string.Empty).Trim();
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var offset = (page - 1) * pageSize;
        var term = (search ?? string.Empty).Trim();
        var result = new BulkRestrictionUpdateModel();

        const string sql = @"
SELECT COUNT_BIG(1)
FROM dbo.RestrictionUploadHistoryTB
WHERE hotel_id=@hotel
  AND (@search='' OR updated_by LIKE @like OR plan_name LIKE @like OR room_type LIKE @like);

SELECT created_at,updated_by,plan_name,room_type,days_text,date_from,date_to,
       min_los,min_stay_through,max_los,cutoff_days,closed_to_arrival,closed_to_departure,stop_sell,clear_all
FROM dbo.RestrictionUploadHistoryTB
WHERE hotel_id=@hotel
  AND (@search='' OR updated_by LIKE @like OR plan_name LIKE @like OR room_type LIKE @like)
ORDER BY created_at DESC
OFFSET @offset ROWS FETCH NEXT @take ROWS ONLY;";

        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
        command.Parameters.Add("@search", SqlDbType.NVarChar, 200).Value = term;
        command.Parameters.Add("@like", SqlDbType.NVarChar, 220).Value = "%" + term + "%";
        command.Parameters.Add("@offset", SqlDbType.Int).Value = offset;
        command.Parameters.Add("@take", SqlDbType.Int).Value = pageSize;
        await connection.OpenAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
            result.Total = Convert.ToInt32(reader[0], CultureInfo.InvariantCulture);

        if (await reader.NextResultAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                result.Rows.Add(new BulkRestrictionUpdateModel
                {
                    DateCreated = FormatDbDateTime(reader["created_at"]),
                    UpdatedBy = DbText(reader["updated_by"]),
                    RatePlan = DbText(reader["plan_name"]),
                    RoomType = DbText(reader["room_type"]),
                    DaysText = DbText(reader["days_text"]),
                    DateFrom = FormatDbDate(reader["date_from"]),
                    DateTo = FormatDbDate(reader["date_to"]),
                    ChangesText = BuildRestrictionHistoryChanges(reader)
                });
            }
        }
        return result;
    }


    private async Task<T> WithConnectionAsync<T>(
        Func<SqlConnection, Task<T>> action,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return await action(connection);
    }

    private sealed record GridMetadata(HashSet<string> Features, bool AllowDerived);

    private async Task<AvailabilityPermissionState> LoadAvailabilityPermissionsCachedAsync(
        string hotelId,
        string userId,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"availability:permissions:{hotelId}:{userId}";
        if (_cache.TryGetValue<AvailabilityPermissionState>(cacheKey, out var cached) && cached != null)
            return cached;

        var value = await WithConnectionAsync(
            connection => LoadAvailabilityPermissionsAsync(connection, hotelId, userId, cancellationToken),
            cancellationToken);

        // Permission cache is deliberately very short so permission changes take effect quickly.
        _cache.Set(cacheKey, value, TimeSpan.FromSeconds(15));
        return value;
    }

    private async Task<List<AvailabilityDbCategory>> LoadCategoriesCachedAsync(
        string hotelId,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"availability:categories:{hotelId}";
        if (_cache.TryGetValue<List<AvailabilityDbCategory>>(cacheKey, out var cached) && cached != null)
            return cached;

        var value = await WithConnectionAsync(
            connection => LoadCategoriesAsync(connection, hotelId, null, cancellationToken),
            cancellationToken);
        _cache.Set(cacheKey, value, TimeSpan.FromSeconds(30));
        return value;
    }

    private async Task<List<AvailabilityDbPlan>> LoadPlansCachedAsync(
        string hotelId,
        IReadOnlyList<string> categoryIds,
        CancellationToken cancellationToken)
    {
        var normalizedIds = categoryIds
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // Do not cache category_plan prices; their values are changed by Save
        // Rates and Base Rate independently of AvailabilityService requests.
        return await WithConnectionAsync(
            connection => LoadPlansAsync(connection, hotelId, normalizedIds, cancellationToken),
            cancellationToken);
    }

    private async Task<GridMetadata> LoadGridMetadataCachedAsync(
        string hotelId,
        int menuId,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"availability:gridmeta:{hotelId}:{menuId}";
        if (_cache.TryGetValue<GridMetadata>(cacheKey, out var cached) && cached != null)
            return cached;

        var value = await WithConnectionAsync(async connection =>
        {
            var features = await LoadHotelRestrictionFeaturesAsync(
                connection, hotelId, menuId, cancellationToken);
            var allowDerived = await IsDerivedRateEditingAllowedAsync(
                connection, hotelId, menuId, cancellationToken);
            return new GridMetadata(features, allowDerived);
        }, cancellationToken);

        _cache.Set(cacheKey, value, TimeSpan.FromSeconds(30));
        return value;
    }

    private async Task<decimal> LoadHotelBaseRateCachedAsync(
        string hotelId,
        CancellationToken cancellationToken)
    {
        // Hotel base-rate changes must be visible on the very next request.
        return await WithConnectionAsync(
            connection => GetHotelBaseRateAsync(connection, hotelId, cancellationToken),
            cancellationToken);
    }

    private async Task<bool> LoadHotelRoundTotalCachedAsync(
        string hotelId,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"availability:hotel-is-round-total:{hotelId}";
        if (_cache.TryGetValue<bool>(cacheKey, out var cached))
            return cached;

        // Read the same property flag already used by Check-In and billing.
        // This controls presentation only; stored rate values remain unchanged.
        var value = await WithConnectionAsync(async connection =>
        {
            const string sql = @"SELECT TOP (1) ISNULL(isRoundTotal, 0)
FROM dbo.HotelsSignUpTB WHERE hotel_id = @hotel";
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            var result = await command.ExecuteScalarAsync(cancellationToken);
            return result is not null && result != DBNull.Value &&
                   Convert.ToBoolean(result, CultureInfo.InvariantCulture);
        }, cancellationToken);
        _cache.Set(cacheKey, value, TimeSpan.FromSeconds(30));
        return value;
    }

    private static string RestrictionRangeCacheKey(
        string hotelId,
        string categoryId,
        string planId,
        DateTime start,
        DateTime end,
        long revision)
        => $"availability:restriction-range:{hotelId}:{categoryId}:{planId}:{start:yyyyMMdd}:{end:yyyyMMdd}:{revision}";

    private void PrimeRestrictionRangeCache(
        string hotelId,
        DateTime start,
        DateTime end,
        IReadOnlyList<AvailabilityDbPlan> plans,
        Dictionary<(string CategoryId, string PlanId, DateTime Date), AvailabilityDbRate> rates,
        long revision)
    {
        // Do not prime the new cache generation with a query started before a save.
        if (revision != RestrictionRevision(hotelId)) return;
        foreach (var plan in plans)
        {
            if (string.IsNullOrWhiteSpace(plan.CategoryId) || string.IsNullOrWhiteSpace(plan.PlanId))
                continue;

            var key = RestrictionRangeCacheKey(hotelId, plan.CategoryId, plan.PlanId, start, end, revision);
            var cutoff = new PlanCutoffDefault(plan.BookingCutoffEnabled, plan.BookingCutoffDays);
            _cache.Set(key, new RestrictionPlanRangeData(rates, cutoff), TimeSpan.FromSeconds(20));
        }
    }

    private async Task<List<AvailabilityDbCategory>> LoadCategoriesAsync(
        SqlConnection connection,
        string hotelId,
        string? categoryId,
        CancellationToken cancellationToken)
    {
        var result = new List<AvailabilityDbCategory>();
        var sql = @"
SELECT localcategoryid, description, ISNULL(no_of_rooms,0) AS no_of_rooms
FROM dbo.create_room
WHERE hotel_id=@hotel
  AND category='Room Rent'" +
  (string.IsNullOrWhiteSpace(categoryId) ? string.Empty : " AND localcategoryid=@category") + @"
ORDER BY ISNULL(orderid,999999), description;";

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        if (!string.IsNullOrWhiteSpace(categoryId))
            command.Parameters.Add("@category", SqlDbType.VarChar, 50).Value = categoryId.Trim();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new AvailabilityDbCategory
            {
                CategoryId = Convert.ToString(reader["localcategoryid"]) ?? string.Empty,
                Name = Convert.ToString(reader["description"]) ?? string.Empty,
                TotalRooms = reader["no_of_rooms"] == DBNull.Value ? 0 : Convert.ToInt32(reader["no_of_rooms"], CultureInfo.InvariantCulture)
            });
        }
        return result;
    }

    private async Task<List<AvailabilityDbPlan>> LoadPlansAsync(
        SqlConnection connection,
        string hotelId,
        IReadOnlyList<string> categoryIds,
        CancellationToken cancellationToken,
        SqlTransaction? transaction = null)
    {
        if (categoryIds.Count == 0) return new List<AvailabilityDbPlan>();
        var inClause = string.Join(",", categoryIds.Select((_, index) => "@cat" + index));
        var sql = $@"
SELECT
    cp.localplanid,
    cp.planname,
    cp.category_id,
    cp.category,
    cp.currency,
    ISNULL(cp.rate,0) AS rate,
    ISNULL(cp.baserate,cp.rate) AS baserate,
    cp.parent_planid,
    ISNULL(cp.percentage,0) AS derived_adjustment,
    ISNULL(cp.changetype,'Percentage') AS derived_change_type,
    ISNULL(p.booking_cutoff_enabled,0) AS booking_cutoff_enabled,
    TRY_CONVERT(int,p.booking_cutoff_days) AS booking_cutoff_days,
    p.orderid AS plan_orderid
FROM dbo.category_plan cp
INNER JOIN dbo.plans p
    ON p.hotel_id=cp.hotel_id
   AND p.localplanid=cp.localplanid
WHERE cp.hotel_id=@hotel
  AND cp.category_id IN ({inClause})
ORDER BY cp.category_id, ISNULL(p.orderid,999999), cp.planname;";

        var result = new List<AvailabilityDbPlan>();
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        for (var i = 0; i < categoryIds.Count; i++)
            command.Parameters.Add("@cat" + i, SqlDbType.VarChar, 50).Value = categoryIds[i];

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new AvailabilityDbPlan
            {
                PlanId = Convert.ToString(reader["localplanid"]) ?? string.Empty,
                PlanName = Convert.ToString(reader["planname"]) ?? string.Empty,
                CategoryId = Convert.ToString(reader["category_id"]) ?? string.Empty,
                CategoryName = Convert.ToString(reader["category"]) ?? string.Empty,
                Currency = Convert.ToString(reader["currency"]) ?? string.Empty,
                DefaultRate = ToDecimal(reader["rate"]),
                BaseRate = ToDecimal(reader["baserate"]),
                ParentPlanName = Convert.ToString(reader["parent_planid"]) ?? string.Empty,
                Adjustment = ToDecimal(reader["derived_adjustment"]),
                ChangeType = Convert.ToString(reader["derived_change_type"]) ?? "Percentage",
                BookingCutoffEnabled = ToBool(reader["booking_cutoff_enabled"]),
                BookingCutoffDays = ToNullableInt(reader["booking_cutoff_days"])
            });
        }
        return result;
    }

    // Inventory must show the saved price of an existing dated row. The
    // uploadfrom flag records origin, not permission to silently replace the
    // stored price on the page. category_plan fills ONLY dates without a row;
    // derived synthetic defaults inherit the effective daily parent price.
    // Note: automatic uploadfrom=0 data still has default/source semantics in
    // writers, so users must audit mismatched legacy 0 rows before re-tagging.
    private static void ApplyEffectivePlanRates(
        IReadOnlyList<AvailabilityDbPlan> plans,
        Dictionary<(string CategoryId, string PlanId, DateTime Date), AvailabilityDbRate> rates,
        DateTime start,
        DateTime end)
    {
        foreach (var categoryPlans in plans.GroupBy(x => x.CategoryId, StringComparer.OrdinalIgnoreCase))
        {
            var byName = categoryPlans.Where(x => !string.IsNullOrWhiteSpace(x.PlanName))
                .GroupBy(x => x.PlanName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);

            for (var day = start.Date; day <= end.Date; day = day.AddDays(1))
            {
                var resolved = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                decimal Resolve(AvailabilityDbPlan plan)
                {
                    if (resolved.TryGetValue(plan.PlanId, out var value)) return value;
                    var key = (plan.CategoryId, plan.PlanId, day);
                    if (!rates.TryGetValue(key, out var daily))
                        return plan.DefaultRate;
                    // Do not replace a persisted date-specific price with
                    // category_plan, regardless of its uploadfrom source flag.
                    // This also keeps collapsed restriction row prices stable.
                    if (!daily.IsSyntheticDefault)
                        return resolved[plan.PlanId] = daily.Rate;

                    if (!visiting.Add(plan.PlanId))
                        return daily.Rate; // Invalid cyclic relationship: preserve existing value.
                    try
                    {
                        if (!plan.IsDerived)
                        {
                            daily.Rate = plan.DefaultRate;
                            daily.BaseRate = plan.BaseRate;
                        }
                        else if (byName.TryGetValue(plan.ParentPlanName, out var parent) &&
                                 !string.Equals(parent.PlanId, plan.PlanId, StringComparison.OrdinalIgnoreCase))
                        {
                            var parentRate = Resolve(parent);
                            var adjustment = string.Equals(plan.ChangeType, "Percentage", StringComparison.OrdinalIgnoreCase)
                                ? parentRate * plan.Adjustment / 100m
                                : plan.Adjustment;
                            daily.BaseRate = parentRate;
                            daily.Rate = Math.Round(parentRate + adjustment, 2, MidpointRounding.AwayFromZero);
                        }
                        return resolved[plan.PlanId] = daily.Rate;
                    }
                    finally { visiting.Remove(plan.PlanId); }
                }

                foreach (var plan in categoryPlans) Resolve(plan);
            }
        }
    }

    private sealed record AvailabilityValue(string Value, string Upload);

    private async Task<Dictionary<(string CategoryId, DateTime Date), AvailabilityValue>> LoadAvailabilityAsync(
        SqlConnection connection,
        string hotelId,
        IReadOnlyList<string> categoryIds,
        DateTime start,
        DateTime end,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<(string, DateTime), AvailabilityValue>();
        if (categoryIds.Count == 0) return result;
        var inClause = string.Join(",", categoryIds.Select((_, index) => "@av" + index));
        var sql = $@"
SELECT category_id,[date],availableroom,upload
FROM dbo.AvailabilityTB
WHERE hotel_id=@hotel
  AND [date] BETWEEN @start AND @end
  AND category_id IN ({inClause});";

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        command.Parameters.Add("@start", SqlDbType.Date).Value = start;
        command.Parameters.Add("@end", SqlDbType.Date).Value = end;
        for (var i = 0; i < categoryIds.Count; i++)
            command.Parameters.Add("@av" + i, SqlDbType.VarChar, 50).Value = categoryIds[i];

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var cat = Convert.ToString(reader["category_id"]) ?? string.Empty;
            var date = Convert.ToDateTime(reader["date"], CultureInfo.InvariantCulture).Date;
            result[(cat, date)] = new AvailabilityValue(
                Convert.ToString(reader["availableroom"], CultureInfo.InvariantCulture) ?? "0",
                Convert.ToString(reader["upload"], CultureInfo.InvariantCulture) ?? string.Empty);
        }
        return result;
    }

    // Read display metadata separately so a missing colour migration does not break Inventory.
    // No caching: colour edits are visible on the next grid refresh.
    private async Task<List<YieldRuleListItem>?> LoadYieldLegendAsync(string hotelId, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            const string sql = @"
SELECT ID,RuleName,RuleColour,RuleType,ChangeType,ChangeValue,ChangeUnit,
       ThresholdMin,ThresholdMax,OccupancyMin,OccupancyMax,TimeFrom,TimeTo,IsActive
FROM dbo.YieldRulesTB WHERE hotel_id=@hotel ORDER BY ISNULL(Priority,0),ID;";
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 20 };
            command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var result = new List<YieldRuleListItem>();
            string Text(string name) => Convert.ToString(reader[name], CultureInfo.InvariantCulture) ?? string.Empty;
            decimal? Number(string name) => reader[name] == DBNull.Value ? null : ToDecimal(reader[name]);
            TimeSpan? Time(string name) => reader[name] is TimeSpan t ? t : TimeSpan.TryParse(Text(name), CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
            while (await reader.ReadAsync(cancellationToken))
            {
                result.Add(new YieldRuleListItem
                {
                    Id = Convert.ToInt32(reader["ID"], CultureInfo.InvariantCulture),
                    RuleName = Text("RuleName"), RuleColour = YieldRulePresentation.Normalize(Text("RuleColour")),
                    RuleType = Text("RuleType"), ChangeType = Text("ChangeType"), ChangeUnit = Text("ChangeUnit"),
                    ChangeValue = Number("ChangeValue"), OccupancyMin = Number("OccupancyMin"), OccupancyMax = Number("OccupancyMax"),
                    ThresholdMin = ToNullableInt(reader["ThresholdMin"]), ThresholdMax = ToNullableInt(reader["ThresholdMax"]),
                    TimeFrom = Time("TimeFrom"), TimeTo = Time("TimeTo"), IsActive = ToBool(reader["IsActive"])
                });
            }
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Yield colour metadata unavailable for hotel {HotelId}.", hotelId);
            return null;
        }
    }

    private async Task<Dictionary<(string CategoryId, string PlanId, DateTime Date), AvailabilityDbRate>> LoadRatesAsync(
        SqlConnection connection,
        string hotelId,
        IReadOnlyList<string> categoryIds,
        DateTime start,
        DateTime end,
        CancellationToken cancellationToken,
        bool includeRestrictionDetails = true)
    {
        var result = new Dictionary<(string, string, DateTime), AvailabilityDbRate>();
        if (categoryIds.Count == 0) return result;
        var inClause = string.Join(",", categoryIds.Select((_, index) => "@ratecat" + index));
        var restrictionColumns = includeRestrictionDetails
            ? ",dr.min_los,dr.min_stay_through,dr.max_los,dr.cutoff_days,dr.closed_to_arrival,dr.closed_to_departure"
            : string.Empty;
        var outerRestrictionColumns = includeRestrictionDetails
            ? ",min_los,min_stay_through,max_los,cutoff_days,closed_to_arrival,closed_to_departure"
            : string.Empty;
        var sql = $@"
;WITH RankedRates AS
(
    SELECT dr.category_id,dr.planid,CONVERT(date,dr.[date]) AS [date],
           dr.rate,
           dr.upload,
           dr.baserate,
           dr.uploadfrom,
           TRY_CONVERT(int,dr.yeildruleid) AS applied_yield_rule_id,
           CASE WHEN TRY_CONVERT(int,dr.uploadfrom) IN (1,2,3)
                   OR NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(50),dr.yeildruleid))),N'') IS NOT NULL
                THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS is_price_override,
           ISNULL(dr.stop_sell,0) AS stop_sell,
           ISNULL(dr.cutoff_stop_sell,0) AS cutoff_stop_sell
           {restrictionColumns},
           ROW_NUMBER() OVER
           (
               PARTITION BY dr.hotel_id,CONVERT(nvarchar(100),dr.category_id),CONVERT(nvarchar(50),dr.planid),CONVERT(date,dr.[date])
               ORDER BY CASE WHEN TRY_CONVERT(int,dr.uploadfrom) IN (1,2,3)
                                   OR NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(50),dr.yeildruleid))),N'') IS NOT NULL
                              THEN 0 ELSE 1 END,
                        CASE WHEN ISNULL(dr.upload,0)=0 THEN 0 ELSE 1 END,
                        dr.ID DESC
           ) AS rn
    FROM dbo.datesrates dr
    WHERE dr.hotel_id=@hotel
      AND dr.[date]>=@start AND dr.[date]<DATEADD(day,1,@end)
      AND dr.category_id IN ({inClause})
)
SELECT category_id,planid,[date],rate,upload,baserate,uploadfrom,is_price_override,applied_yield_rule_id,
       stop_sell,cutoff_stop_sell
       {outerRestrictionColumns}
FROM RankedRates
WHERE rn=1;";

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        command.Parameters.Add("@start", SqlDbType.Date).Value = start;
        command.Parameters.Add("@end", SqlDbType.Date).Value = end;
        for (var i = 0; i < categoryIds.Count; i++)
            command.Parameters.Add("@ratecat" + i, SqlDbType.VarChar, 50).Value = categoryIds[i];

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var cat = Convert.ToString(reader["category_id"]) ?? string.Empty;
            var plan = Convert.ToString(reader["planid"]) ?? string.Empty;
            var date = Convert.ToDateTime(reader["date"], CultureInfo.InvariantCulture).Date;
            result[(cat, plan, date)] = new AvailabilityDbRate
            {
                Rate = ToDecimal(reader["rate"]),
                Upload = Convert.ToString(reader["upload"], CultureInfo.InvariantCulture) ?? string.Empty,
                UploadFrom = Convert.ToString(reader["uploadfrom"], CultureInfo.InvariantCulture) ?? string.Empty,
                IsExplicitPriceOverride = reader["is_price_override"] != DBNull.Value && Convert.ToBoolean(reader["is_price_override"], CultureInfo.InvariantCulture),
                BaseRate = ToDecimal(reader["baserate"]),
                AppliedYieldRuleId = ToNullableInt(reader["applied_yield_rule_id"]),
                StoredPreYieldRate = reader["baserate"] == DBNull.Value ? null : ToDecimal(reader["baserate"]),
                StopSell = ToBool(reader["stop_sell"]),
                CutoffStopSell = ToBool(reader["cutoff_stop_sell"]),
                MinStayArrival = includeRestrictionDetails ? ToNullableInt(reader["min_los"]) : null,
                MinStayThrough = includeRestrictionDetails ? ToNullableInt(reader["min_stay_through"]) : null,
                MaxStay = includeRestrictionDetails ? ToNullableInt(reader["max_los"]) : null,
                CutoffDays = includeRestrictionDetails ? ToNullableInt(reader["cutoff_days"]) : null,
                ClosedToArrival = includeRestrictionDetails ? ToNullableBool(reader["closed_to_arrival"]) : null,
                ClosedToDeparture = includeRestrictionDetails ? ToNullableBool(reader["closed_to_departure"]) : null
            };
        }
        // Uniform Rate Plans intentionally have no datesrates rows. Use category_plan
        // as the effective default for every missing date; explicit daily/Yield/stop-sell
        // records read above always win.
        await reader.DisposeAsync();
        await using (var defaultsCommand = new SqlCommand($@"
SELECT CONVERT(nvarchar(100),category_id) AS category_id,
       CONVERT(nvarchar(50),localplanid) AS planid,
       TRY_CONVERT(decimal(18,2),rate) AS rate,
       TRY_CONVERT(decimal(18,2),baserate) AS baserate,
       ISNULL(TRY_CONVERT(int,stopsell),0) AS stopsell
FROM dbo.category_plan
WHERE hotel_id=@hotel
  AND TRY_CONVERT(decimal(18,2),rate) IS NOT NULL
  AND CONVERT(nvarchar(100),category_id) IN ({inClause});", connection))
        {
            defaultsCommand.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            for (var i = 0; i < categoryIds.Count; i++)
                defaultsCommand.Parameters.Add("@ratecat" + i, SqlDbType.VarChar, 50).Value = categoryIds[i];
            await using var defaultsReader = await defaultsCommand.ExecuteReaderAsync(cancellationToken);
            while (await defaultsReader.ReadAsync(cancellationToken))
            {
                var cat = Convert.ToString(defaultsReader["category_id"]) ?? string.Empty;
                var plan = Convert.ToString(defaultsReader["planid"]) ?? string.Empty;
                if (cat.Length == 0 || plan.Length == 0) continue;
                var defaultRate = ToDecimal(defaultsReader["rate"]);
                var baseRate = ToDecimal(defaultsReader["baserate"]);
                var stopped = ToBool(defaultsReader["stopsell"]);
                for (var day = start.Date; day <= end.Date; day = day.AddDays(1))
                {
                    var key = (cat, plan, day);
                    if (!result.ContainsKey(key))
                        result.Add(key, new AvailabilityDbRate
                        {
                            Rate = defaultRate,
                            BaseRate = baseRate,
                            Upload = "1",
                            UploadFrom = "0",
                            IsSyntheticDefault = true,
                            StopSell = stopped
                        });
                }
            }
        }
        return result;
    }

    private sealed record RestrictionPlanRangeData(
        Dictionary<(string CategoryId, string PlanId, DateTime Date), AvailabilityDbRate> Rates,
        PlanCutoffDefault? Cutoff);

    private async Task<RestrictionPlanRangeData> LoadRestrictionPlanRangeAsync(
        SqlConnection connection,
        string hotelId,
        string categoryId,
        string planId,
        DateTime start,
        DateTime end,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT TOP (1)
       ISNULL(booking_cutoff_enabled,0) AS booking_cutoff_enabled,
       TRY_CONVERT(int,booking_cutoff_days) AS booking_cutoff_days
FROM dbo.plans
WHERE hotel_id=@hotel
  AND CONVERT(nvarchar(50),localplanid)=@plan
ORDER BY id DESC;

;WITH RankedRates AS
(
    SELECT CONVERT(date,[date]) AS [date],rate,upload,baserate,uploadfrom,
           ISNULL(stop_sell,0) AS stop_sell,
           ISNULL(cutoff_stop_sell,0) AS cutoff_stop_sell,
           min_los,min_stay_through,max_los,cutoff_days,
           closed_to_arrival,closed_to_departure,
           ROW_NUMBER() OVER
           (
               PARTITION BY hotel_id,CONVERT(nvarchar(100),category_id),CONVERT(nvarchar(50),planid),CONVERT(date,[date])
               ORDER BY CASE WHEN TRY_CONVERT(int,uploadfrom) IN (1,2,3)
                                  OR NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(50),yeildruleid))),N'') IS NOT NULL
                              THEN 0 ELSE 1 END,
                        CASE WHEN ISNULL(upload,0)=0 THEN 0 ELSE 1 END,
                        ID DESC
           ) AS rn
    FROM dbo.datesrates
    WHERE hotel_id=@hotel
      AND category_id=@category
      AND planid=@plan
      AND [date]>=@start AND [date]<DATEADD(day,1,@end)
)
SELECT [date],rate,upload,baserate,uploadfrom,stop_sell,cutoff_stop_sell,
       min_los,min_stay_through,max_los,cutoff_days,closed_to_arrival,closed_to_departure
FROM RankedRates
WHERE rn=1
ORDER BY [date];";

        var rates = new Dictionary<(string, string, DateTime), AvailabilityDbRate>();
        PlanCutoffDefault? cutoff = null;

        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        command.Parameters.Add("@category", SqlDbType.VarChar, 50).Value = categoryId;
        command.Parameters.Add("@plan", SqlDbType.VarChar, 50).Value = planId;
        command.Parameters.Add("@start", SqlDbType.Date).Value = start.Date;
        command.Parameters.Add("@end", SqlDbType.Date).Value = end.Date;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            cutoff = new PlanCutoffDefault(
                ToBool(reader["booking_cutoff_enabled"]),
                ToNullableInt(reader["booking_cutoff_days"]));
        }

        if (await reader.NextResultAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var date = Convert.ToDateTime(reader["date"], CultureInfo.InvariantCulture).Date;
                rates[(categoryId, planId, date)] = new AvailabilityDbRate
                {
                    Rate = ToDecimal(reader["rate"]),
                    Upload = Convert.ToString(reader["upload"], CultureInfo.InvariantCulture) ?? string.Empty,
                    UploadFrom = Convert.ToString(reader["uploadfrom"], CultureInfo.InvariantCulture) ?? string.Empty,
                    BaseRate = ToDecimal(reader["baserate"]),
                    StopSell = ToBool(reader["stop_sell"]),
                    CutoffStopSell = ToBool(reader["cutoff_stop_sell"]),
                    MinStayArrival = ToNullableInt(reader["min_los"]),
                    MinStayThrough = ToNullableInt(reader["min_stay_through"]),
                    MaxStay = ToNullableInt(reader["max_los"]),
                    CutoffDays = ToNullableInt(reader["cutoff_days"]),
                    ClosedToArrival = ToNullableBool(reader["closed_to_arrival"]),
                    ClosedToDeparture = ToNullableBool(reader["closed_to_departure"])
                };
            }
        }

        // A uniform Rate Plan is not materialized in datesrates. Fill missing
        // calendar cells from its category_plan default without overriding dated
        // prices or restriction-specific records.
        await reader.DisposeAsync();
        await using (var defaults = new SqlCommand(@"
SELECT TOP (1) TRY_CONVERT(decimal(18,2),rate) AS rate,
       TRY_CONVERT(decimal(18,2),baserate) AS baserate,
       ISNULL(TRY_CONVERT(int,stopsell),0) AS stopsell
FROM dbo.category_plan
WHERE hotel_id=@hotel AND CONVERT(nvarchar(100),category_id)=@category
  AND CONVERT(nvarchar(50),localplanid)=@plan
ORDER BY id DESC;", connection))
        {
            defaults.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            defaults.Parameters.Add("@category", SqlDbType.VarChar, 50).Value = categoryId;
            defaults.Parameters.Add("@plan", SqlDbType.VarChar, 50).Value = planId;
            await using var defaultReader = await defaults.ExecuteReaderAsync(cancellationToken);
            if (await defaultReader.ReadAsync(cancellationToken) && defaultReader["rate"] != DBNull.Value)
            {
                var rate = ToDecimal(defaultReader["rate"]);
                var baseRate = ToDecimal(defaultReader["baserate"]);
                var stopSell = ToBool(defaultReader["stopsell"]);
                for (var day = start.Date; day <= end.Date; day = day.AddDays(1))
                {
                    var key = (categoryId, planId, day);
                    if (!rates.ContainsKey(key)) rates.Add(key, new AvailabilityDbRate
                    {
                        Rate = rate,
                        BaseRate = baseRate,
                        StopSell = stopSell,
                        Upload = "1",
                        UploadFrom = "0",
                        IsSyntheticDefault = true
                    });
                }
            }
        }
        return new RestrictionPlanRangeData(rates, cutoff);
    }

    private sealed record PlanCutoffDefault(bool Enabled, int? Days);

    private async Task<Dictionary<string, PlanCutoffDefault>> LoadPlanCutoffDefaultsAsync(
        SqlConnection connection,
        string hotelId,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, PlanCutoffDefault>(StringComparer.OrdinalIgnoreCase);
        const string sql = @"
SELECT P.localplanid,P.booking_cutoff_enabled,P.booking_cutoff_days
FROM
(
    SELECT CONVERT(nvarchar(50),localplanid) AS localplanid,
           ISNULL(booking_cutoff_enabled,0) AS booking_cutoff_enabled,
           TRY_CONVERT(int,booking_cutoff_days) AS booking_cutoff_days,
           ROW_NUMBER() OVER(PARTITION BY CONVERT(nvarchar(50),localplanid) ORDER BY id DESC) AS rn
    FROM dbo.plans
    WHERE hotel_id=@hotel
) P
WHERE P.rn=1;";

        try
        {
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var planId = Convert.ToString(reader["localplanid"]) ?? string.Empty;
                result[planId] = new PlanCutoffDefault(ToBool(reader["booking_cutoff_enabled"]), ToNullableInt(reader["booking_cutoff_days"]));
            }
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "Plan booking-cutoff defaults could not be loaded for hotel {HotelId}.", hotelId);
        }
        return result;
    }

    private async Task<Dictionary<(string CategoryName, DateTime Date), int>> LoadOccupiedCountsAsync(
        SqlConnection connection,
        string hotelId,
        IReadOnlyList<string> categoryNames,
        DateTime start,
        DateTime end,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<(string, DateTime), int>();
        if (categoryNames.Count == 0) return result;
        var inClause = string.Join(",", categoryNames.Select((_, index) => "@occ" + index));
        var sql = $@"
DECLARE @startDate DATE=@start;
DECLARE @endDate DATE=@end;
DECLARE @dayCount INT=DATEDIFF(DAY,@startDate,@endDate)+1;
;WITH Numbers AS
(
    SELECT TOP (CASE WHEN @dayCount > 0 THEN @dayCount ELSE 0 END)
           ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
    FROM sys.all_objects a
    CROSS JOIN sys.all_objects b
), CalendarDays AS
(
    SELECT DATEADD(DAY,n,@startDate) AS TheDate
    FROM Numbers
), stays AS
(
    SELECT p.Type AS CatName,p.room_no,TRY_CONVERT(date,p.ArrivalDate) AS Arr,TRY_CONVERT(date,p.DepartureDate) AS Dep
    FROM dbo.payments p
    INNER JOIN dbo.GuestInformationLogTB gi ON gi.reg_id=p.reg_id AND gi.hotel_id=p.hotel_id
    WHERE p.hotel_id=@hotel
      AND p.Type IN ({inClause})
      AND ISNULL(p.descr,'')='Room Rent'
      AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('check in','checked in','checkin','reservation','provisional','tentative')
      AND TRY_CONVERT(date,p.ArrivalDate)<DATEADD(DAY,1,@endDate)
      AND @startDate<TRY_CONVERT(date,p.DepartureDate)
    UNION ALL
    SELECT p.Type AS CatName,p.room_no,TRY_CONVERT(date,p.ArrivalDate) AS Arr,TRY_CONVERT(date,p.DepartureDate) AS Dep
    FROM dbo.payments p
    INNER JOIN dbo.NewReservationsTB nr ON nr.reg_id=p.reg_id AND nr.hotel_id=p.hotel_id
    WHERE p.hotel_id=@hotel
      AND p.Type IN ({inClause})
      AND ISNULL(p.descr,'')='Room Rent'
      AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('check in','checked in','checkin','reservation','provisional','tentative')
      AND TRY_CONVERT(date,p.ArrivalDate)<DATEADD(DAY,1,@endDate)
      AND @startDate<TRY_CONVERT(date,p.DepartureDate)
), valid_occ AS
(
    SELECT s.CatName,d.TheDate,s.room_no
    FROM stays s
    INNER JOIN CalendarDays d
        ON s.Arr<=d.TheDate AND d.TheDate<s.Dep
    INNER JOIN dbo.RoomsTB rt
        ON rt.Hotel_id=@hotel
       AND rt.room_no=s.room_no
       AND ISNULL(rt.room_category,'')=s.CatName
    WHERE NOT EXISTS
    (
        SELECT 1
        FROM dbo.RoomBlocksTB rb
        WHERE rb.HotelID=rt.Hotel_id
          AND rb.RoomNo=rt.room_no
          AND rb.IsActive=1
          AND TRY_CONVERT(date,rb.BlockStartDate)<=d.TheDate
          AND d.TheDate<=TRY_CONVERT(date,rb.BlockEndDate)
    )
)
SELECT CatName,TheDate,COUNT(DISTINCT room_no) AS Occupied
FROM valid_occ
GROUP BY CatName,TheDate;";

        try
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
            command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            command.Parameters.Add("@start", SqlDbType.Date).Value = start;
            command.Parameters.Add("@end", SqlDbType.Date).Value = end;
            for (var i = 0; i < categoryNames.Count; i++)
                command.Parameters.Add("@occ" + i, SqlDbType.VarChar, 200).Value = categoryNames[i];

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = Convert.ToString(reader["CatName"]) ?? string.Empty;
                var date = Convert.ToDateTime(reader["TheDate"], CultureInfo.InvariantCulture).Date;
                var count = Convert.ToInt32(reader["Occupied"], CultureInfo.InvariantCulture);
                result[(name, date)] = count;
            }
        }
        catch (SqlException ex)
        {
            _logger.LogWarning(ex, "Net Booking counts could not be loaded for hotel {HotelId}.", hotelId);
        }
        return result;
    }

    private static void AddRestrictionRows(
        AvailabilityGridRow row,
        ISet<string> enabledFeatures,
        bool canUpdateRestriction)
    {
        // Keep only restriction definitions in the initial page model. The actual
        // date cells are loaded on demand when the user expands a rate plan.
        // This removes hundreds/thousands of hidden TD elements from the first render.
        var definitions = new[]
        {
            new RestrictionUiDefinition("min_stay_arrival", "Min Stay Arrival", false, 1, 999),
            new RestrictionUiDefinition("min_stay_through", "Min Stay Through", false, 1, 999),
            new RestrictionUiDefinition("max_stay", "Max Stay", false, 0, 999),
            new RestrictionUiDefinition("booking_cutoff", "Booking Cutoff", false, 0, 365),
            new RestrictionUiDefinition("closed_to_arrival", "Closed To Arrival", true, 0, 1),
            new RestrictionUiDefinition("closed_to_departure", "Closed To Departure", true, 0, 1),
            new RestrictionUiDefinition("stop_sell", "Stop Sell", true, 0, 1)
        };

        foreach (var definition in definitions)
        {
            if (!IsRestrictionFeatureEnabled(enabledFeatures, definition.Key))
                continue;

            row.Restrictions.Add(new AvailabilityRestrictionRow
            {
                Key = definition.Key,
                Label = definition.Label,
                IsBoolean = definition.IsBoolean,
                Minimum = definition.Minimum,
                Maximum = definition.Maximum,
                Editable = canUpdateRestriction
            });
        }
    }

    private static string AvailabilityVisualState(DateTime date, DateTime today, bool exists, string? upload, string? value)
    {
        if (decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var shown) && shown < 0m) return "negative";
        if (date.Date < today.Date) return "past";
        if (!exists) return "missing";
        return string.Equals(upload, "1", StringComparison.OrdinalIgnoreCase) ? "normal" : "pending";
    }

    private static string RateVisualState(AvailabilityDbRate? rate)
    {
        // Keep the WebForms blocked-rate colour as the highest priority.
        if (rate?.EffectiveStopSell == true) return "stop-sell";
        if (rate != null && rate.Rate < 0m) return "negative";

        // Requested MVC visual rule: only rates changed by Yield are highlighted.
        // The legacy AvailabilitySetup page uses uploadfrom='2' for the special
        // light-yellow rate state. Other uploaded/manual rate rows remain neutral.
        if (string.Equals(rate?.UploadFrom, "2", StringComparison.OrdinalIgnoreCase))
            return "rate-yield-change";

        return rate == null ? "rate-missing" : "rate-normal";
    }

    private sealed class AvailabilityPermissionState
    {
        public int MenuId { get; init; }
        public HashSet<string> Allowed { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> All { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool HasAction(string actionName)
        {
            if (MenuId <= 0 || string.IsNullOrWhiteSpace(actionName)) return false;
            // Same default rule as legacy PermissionHelper.HasAction once the page is mapped:
            // an action that is not configured for the page remains available.
            if (!All.Contains(actionName)) return true;
            return Allowed.Contains(actionName);
        }
    }

    private async Task<AvailabilityPermissionState> LoadAvailabilityPermissionsAsync(
        SqlConnection connection,
        string hotelId,
        string userId,
        CancellationToken cancellationToken)
    {
        var state = new AvailabilityPermissionState
        {
            MenuId = await ResolveAvailabilityMenuIdAsync(connection, cancellationToken)
        };

        if (state.MenuId <= 0 || string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(userId))
            return state;

        const string sql = @"
SELECT
    pa.action_name,
    ISNULL(resolved.is_allowed,0) AS is_allowed
FROM dbo.PageActionsTB pa
OUTER APPLY
(
    SELECT TOP (1) uap.is_allowed
    FROM dbo.UserActionPermissionsTB uap
    WHERE uap.action_id=pa.action_id
      AND uap.menuid=pa.menuid
      AND ISNULL(uap.is_active,0)=1
      AND
      (
          (CONVERT(varchar(50),uap.hotel_id)=@hotel
           AND LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for,''))))='hotel')
          OR
          (CONVERT(varchar(50),uap.user_id)=@user
           AND CONVERT(varchar(50),uap.hotel_id) IN (@hotel,'-1'))
      )
    ORDER BY
        CASE
            WHEN CONVERT(varchar(50),uap.hotel_id)=@hotel
             AND CONVERT(varchar(50),uap.user_id)=@user
             AND LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for,''))))<>'hotel' THEN 0
            WHEN CONVERT(varchar(50),uap.hotel_id)=@hotel
             AND LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for,''))))='hotel' THEN 1
            WHEN CONVERT(varchar(50),uap.hotel_id)=@hotel
             AND CONVERT(varchar(50),uap.user_id)=@user THEN 2
            WHEN CONVERT(varchar(50),uap.hotel_id)='-1'
             AND CONVERT(varchar(50),uap.user_id)=@user THEN 3
            ELSE 4
        END,
        ISNULL(uap.updated_date,uap.created_date) DESC,
        uap.permission_id DESC
) resolved
WHERE pa.menuid=@menuid
  AND ISNULL(pa.is_active,0)=1
ORDER BY pa.action_name;";

        try
        {
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId.Trim();
            command.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId.Trim();
            command.Parameters.Add("@menuid", SqlDbType.Int).Value = state.MenuId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var action = (Convert.ToString(reader["action_name"]) ?? string.Empty).Trim();
                if (action.Length == 0) continue;
                state.All.Add(action);
                if (reader["is_allowed"] != DBNull.Value && Convert.ToBoolean(reader["is_allowed"], CultureInfo.InvariantCulture))
                    state.Allowed.Add(action);
            }
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "Availability action permissions could not be loaded for hotel {HotelId}.", hotelId);
        }

        return state;
    }

    private static async Task<int> ResolveAvailabilityMenuIdAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        // Prefer the original WebForms page name because existing permission records use it.
        const string sql = @"
SELECT TOP (1) menu_id
FROM dbo.AddMenuTB
WHERE ISNULL([show],1)=1
  AND LOWER(REPLACE(REPLACE(ISNULL(page_name,''),'.aspx',''),' ',''))
      IN ('availabilitysetup','availability','availibiltysetup','availibilty')
ORDER BY CASE WHEN LOWER(ISNULL(page_name,''))='availabilitysetup' THEN 0
              WHEN LOWER(ISNULL(page_name,''))='availabilitysetup.aspx' THEN 1 ELSE 2 END,
         menu_id;";
        try
        {
            await using var command = new SqlCommand(sql, connection);
            var value = await command.ExecuteScalarAsync(cancellationToken);
            return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    private async Task<HashSet<string>> LoadHotelRestrictionFeaturesAsync(
        SqlConnection connection,
        string hotelId,
        int menuId,
        CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (menuId <= 0 || string.IsNullOrWhiteSpace(hotelId)) return result;

        const string sql = @"
SELECT pa.action_name
FROM dbo.PageActionsTB pa
OUTER APPLY
(
    SELECT TOP (1) uap.is_allowed
    FROM dbo.UserActionPermissionsTB uap
    WHERE uap.action_id=pa.action_id
      AND uap.menuid=pa.menuid
      AND CONVERT(varchar(50),uap.hotel_id)=@hotel
      AND LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for,''))))='hotel'
      AND ISNULL(uap.is_active,0)=1
    ORDER BY ISNULL(uap.updated_date,uap.created_date) DESC,uap.permission_id DESC
) hotelPermission
WHERE pa.menuid=@menuid
  AND ISNULL(pa.is_active,0)=1
  AND ISNULL(hotelPermission.is_allowed,0)=1;";
        try
        {
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId.Trim();
            command.Parameters.Add("@menuid", SqlDbType.Int).Value = menuId;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var action = NormalizePermissionName(Convert.ToString(reader["action_name"]));
                if (action.Length > 0) result.Add(action);
            }
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "Availability restriction features could not be loaded for hotel {HotelId}.", hotelId);
        }
        return result;
    }

    private static bool IsRestrictionFeatureEnabled(ISet<string> enabledActions, string restrictionKey)
    {
        foreach (var alias in RestrictionFeatureAliases(restrictionKey))
        {
            if (enabledActions.Contains(NormalizePermissionName(alias))) return true;
        }
        return false;
    }

    private static IEnumerable<string> RestrictionFeatureAliases(string key)
        => (key ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "min_stay_arrival" => new[] { "MinStayArrival", "Min Stay Arrival", "Min Arrival Stay", "MinimumStayArrival", "Minimum Stay Arrival", "Minimum Arrival Stay" },
            "min_stay_through" => new[] { "MinStayThrough", "Min Stay Through", "MinimumStayThrough", "Minimum Stay Through" },
            "max_stay" => new[] { "MaxStay", "Max Stay", "MaximumStay", "Maximum Stay" },
            "booking_cutoff" => new[] { "BookingCutoff", "Booking Cutoff", "BookingCutoffDays", "Booking Cutoff Days" },
            "closed_to_arrival" => new[] { "ClosedToArrival", "Closed To Arrival", "CloseToArrival", "Close To Arrival" },
            "closed_to_departure" => new[] { "ClosedToDeparture", "Closed To Departure", "CloseToDeparture", "Close To Departure" },
            "stop_sell" => new[] { "StopSell", "Stop Sell", "SellingStatus", "Selling Status" },
            _ => Array.Empty<string>()
        };

    private static string NormalizePermissionName(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : new string(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private async Task<bool> IsDerivedRateEditingAllowedAsync(
        SqlConnection connection,
        string hotelId,
        int menuId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(hotelId) || menuId <= 0) return false;
        const string sql = @"
SELECT TOP (1) hotelPermission.is_allowed
FROM dbo.PageActionsTB pa
OUTER APPLY
(
    SELECT TOP (1) uap.is_allowed
    FROM dbo.UserActionPermissionsTB uap
    WHERE uap.action_id=pa.action_id
      AND uap.menuid=pa.menuid
      AND CONVERT(varchar(50),uap.hotel_id)=@hotel
      AND LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for,''))))='hotel'
      AND ISNULL(uap.is_active,0)=1
    ORDER BY ISNULL(uap.updated_date,uap.created_date) DESC,uap.permission_id DESC
) hotelPermission
WHERE pa.menuid=@menuid
  AND pa.action_name='EnableDerivedRateEditing'
  AND ISNULL(pa.is_active,0)=1;";
        try
        {
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId.Trim();
            command.Parameters.Add("@menuid", SqlDbType.Int).Value = menuId;
            var value = await command.ExecuteScalarAsync(cancellationToken);
            return value != null && value != DBNull.Value && Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "Derived-rate permission could not be read for hotel {HotelId}.", hotelId);
            return false;
        }
    }

    private static async Task<decimal> GetHotelBaseRateAsync(
        SqlConnection connection,
        string hotelId,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT TOP (1) rate
FROM dbo.baserate
WHERE hotel_id=@hotel
ORDER BY id DESC;";
        try
        {
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId ?? string.Empty;
            var value = await command.ExecuteScalarAsync(cancellationToken);
            if (value == null || value == DBNull.Value) return 0m;
            var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
            return decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0m;
        }
        catch
        {
            return 0m;
        }
    }

    private static List<(AvailabilityDbPlan Plan, decimal Rate)> BuildAffectedRates(
        IReadOnlyList<AvailabilityDbPlan> plans,
        AvailabilityDbPlan selected,
        decimal selectedFinalRate)
    {
        var result = new List<(AvailabilityDbPlan, decimal)> { (selected, Math.Round(selectedFinalRate, 2, MidpointRounding.AwayFromZero)) };
        var queue = new Queue<(AvailabilityDbPlan Plan, decimal Rate)>();
        queue.Enqueue((selected, selectedFinalRate));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { selected.PlanId };

        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            foreach (var child in plans.Where(x =>
                         !seen.Contains(x.PlanId) &&
                         x.ParentPlanName.Equals(parent.Plan.PlanName, StringComparison.OrdinalIgnoreCase)))
            {
                var childRate = ApplyAdjustment(parent.Rate, child.Adjustment, child.ChangeType);
                childRate = Math.Round(childRate, 2, MidpointRounding.AwayFromZero);
                result.Add((child, childRate));
                seen.Add(child.PlanId);
                queue.Enqueue((child, childRate));
            }
        }
        return result;
    }

    private static decimal ApplyAdjustment(decimal baseAmount, decimal adjustment, string changeType)
        => IsValueType(changeType)
            ? baseAmount + adjustment
            : baseAmount + (baseAmount * (adjustment / 100m));

    private static decimal ReverseAdjustment(decimal finalRate, decimal adjustment, string changeType)
    {
        if (IsValueType(changeType))
        {
            var value = finalRate - adjustment;
            if (value <= 0m) throw new InvalidOperationException("The rate-plan value offset produces an invalid base rate.");
            return value;
        }
        var multiplier = 1m + adjustment / 100m;
        if (multiplier <= 0m) throw new InvalidOperationException("The rate-plan percentage offset must be greater than -100%.");
        return finalRate / multiplier;
    }

    private static bool IsValueType(string value)
    {
        value = (value ?? string.Empty).Trim().ToLowerInvariant();
        return value is "value" or "v" or "amount" or "fixed" or "flat";
    }

    private static async Task UpsertAvailabilityAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string hotelId,
        string categoryId,
        DateTime date,
        int availableRooms,
        string userName,
        string systemName,
        string ip,
        string currentDate,
        CancellationToken cancellationToken)
    {
        const string sql = @"
MERGE dbo.AvailabilityTB WITH (HOLDLOCK) AS T
USING (SELECT @hotel AS hotel_id,@category AS category_id,@date AS [date]) AS S
ON T.hotel_id=S.hotel_id AND T.category_id=S.category_id AND T.[date]=S.[date]
WHEN MATCHED AND ISNULL(CONVERT(varchar(50),T.availableroom),'')<>@rooms THEN
    UPDATE SET availableroom=@rooms,ip=@ip,systemName=@system,username=@username,upload='0',currentdate=@currentdate
WHEN NOT MATCHED THEN
    INSERT ([date],availableroom,ip,systemName,username,category_id,hotel_id,upload,currentdate)
    VALUES (@date,@rooms,@ip,@system,@username,@category,@hotel,'0',@currentdate);";

        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        command.Parameters.Add("@category", SqlDbType.VarChar, 50).Value = categoryId;
        command.Parameters.Add("@date", SqlDbType.Date).Value = date;
        command.Parameters.Add("@rooms", SqlDbType.VarChar, 50).Value = availableRooms.ToString(CultureInfo.InvariantCulture);
        command.Parameters.Add("@ip", SqlDbType.VarChar, 100).Value = ip ?? string.Empty;
        command.Parameters.Add("@system", SqlDbType.VarChar, 200).Value = systemName ?? string.Empty;
        command.Parameters.Add("@username", SqlDbType.VarChar, 200).Value = userName ?? string.Empty;
        command.Parameters.Add("@currentdate", SqlDbType.VarChar, 50).Value = currentDate;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertRateAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string hotelId,
        string categoryId,
        string planId,
        DateTime date,
        decimal rate,
        decimal baseRate,
        string userName,
        string systemName,
        string ip,
        CancellationToken cancellationToken,
        string rateSource = "CellEdit")
    {
        // Source codes: 1=BulkUpdate, 2=Yield, 3=CellEdit, 0=rate-plan default.
        // Any genuine manual price change clears the previous Yield rule marker,
        // allowing exactly one new application when that source is enabled in the rule.
        // A same-price resave keeps the previous marker and pre-Yield baseline.
        const string sql = @"
MERGE dbo.datesrates WITH (HOLDLOCK) AS T
USING (SELECT @hotel AS hotel_id,@category AS category_id,@plan AS planid,@date AS [date]) AS S
ON T.hotel_id=S.hotel_id AND T.category_id=S.category_id AND T.planid=S.planid AND T.[date]=S.[date]
WHEN MATCHED AND (
       TRY_CONVERT(decimal(18,4),T.rate) IS NULL
       OR TRY_CONVERT(decimal(18,4),T.rate) <> @rate
       OR ISNULL(TRY_CONVERT(int,T.uploadfrom),0) <> @uploadFrom
    ) THEN
    UPDATE SET rate=@rate,
               -- A same-price resave must not replace the pre-Yield baseline;
               -- that baseline is needed to restore the price on rule disable.
               baserate=CASE WHEN TRY_CONVERT(decimal(18,4),T.rate)=@rate
                                      AND NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(50),T.yeildruleid))), '') IS NOT NULL
                             THEN T.baserate ELSE @baserate END,
               ip=@ip,systemName=@system,username=@username,
               currentdate=GETDATE(),upload='0',uploadfrom=CONVERT(varchar(2),@uploadFrom),
               -- A genuine USER price change is a new Yield application cycle.
               -- The next evaluator may apply ONE eligible rule to @rate.
               yeildruleid=CASE WHEN TRY_CONVERT(decimal(18,4),T.rate) <> @rate
                                    OR TRY_CONVERT(decimal(18,4),T.rate) IS NULL
                               THEN '' ELSE T.yeildruleid END
WHEN NOT MATCHED THEN
    INSERT ([date],rate,baserate,ip,systemName,username,category_id,hotel_id,currentdate,planid,upload,uploadfrom,yeildruleid)
    VALUES (@date,@rate,@baserate,@ip,@system,@username,@category,@hotel,GETDATE(),@plan,'0',CONVERT(varchar(2),@uploadFrom),'');";

        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        command.Parameters.Add("@category", SqlDbType.VarChar, 50).Value = categoryId;
        command.Parameters.Add("@plan", SqlDbType.VarChar, 50).Value = planId;
        command.Parameters.Add("@date", SqlDbType.Date).Value = date;
        var rateParameter = command.Parameters.Add("@rate", SqlDbType.Decimal);
        rateParameter.Precision = 18; rateParameter.Scale = 2; rateParameter.Value = rate;
        var baseParameter = command.Parameters.Add("@baserate", SqlDbType.Decimal);
        baseParameter.Precision = 18; baseParameter.Scale = 4; baseParameter.Value = baseRate;
        command.Parameters.Add("@ip", SqlDbType.VarChar, 100).Value = ip ?? string.Empty;
        command.Parameters.Add("@system", SqlDbType.VarChar, 200).Value = systemName ?? string.Empty;
        command.Parameters.Add("@username", SqlDbType.VarChar, 200).Value = userName ?? string.Empty;
        command.Parameters.Add("@uploadFrom", SqlDbType.Int).Value =
            string.Equals(rateSource, "BulkUpdate", StringComparison.OrdinalIgnoreCase) ? 1 : 3;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertRestrictionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string hotelId,
        string categoryId,
        string planId,
        DateTime date,
        string dbColumn,
        object value,
        bool isBoolean,
        string userName,
        string systemName,
        string ip,
        decimal? initialRate,
        decimal? initialBaseRate,
        CancellationToken cancellationToken)
    {
        var allowedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "min_los","min_stay_through","max_los","cutoff_days","closed_to_arrival","closed_to_departure","stop_sell"
        };
        if (!allowedColumns.Contains(dbColumn)) throw new InvalidOperationException("Unsafe restriction column.");

        var sql = $@"
MERGE dbo.datesrates WITH (HOLDLOCK) AS T
USING
(
    SELECT @date AS [date],@hotel AS hotel_id,@category AS category_id,@plan AS planid,
           cp.rate AS cp_rate,cp.baserate AS cp_baserate,prev.rate AS prev_rate,prev.baserate AS prev_baserate
    FROM (SELECT 1 AS n) seed
    OUTER APPLY
    (
        SELECT TOP 1 cp2.rate,cp2.baserate
        FROM dbo.category_plan cp2
        WHERE cp2.hotel_id=@hotel AND cp2.category_id=@category AND cp2.localplanid=@plan
        ORDER BY cp2.ID DESC
    ) cp
    OUTER APPLY
    (
        SELECT TOP 1 dr2.rate,dr2.baserate
        FROM dbo.datesrates dr2
        WHERE dr2.hotel_id=@hotel AND dr2.category_id=@category AND dr2.planid=@plan AND dr2.[date]<@date
        ORDER BY dr2.[date] DESC
    ) prev
) AS S
ON T.hotel_id=S.hotel_id AND T.category_id=S.category_id AND T.planid=S.planid AND T.[date]=S.[date]
WHEN MATCHED THEN
    UPDATE SET T.[{dbColumn}]=@value,T.restr_updated_at=GETDATE(),T.restr_updated_by=@username,
               T.currentdate=GETDATE(),T.username=@username,T.systemName=@system,T.ip=@ip,
               T.restr_upload=0,T.restr_uploadfrom=1
WHEN NOT MATCHED THEN
    INSERT ([date],rate,baserate,ip,systemName,username,category_id,hotel_id,currentdate,planid,
            [{dbColumn}],restr_updated_at,restr_updated_by,restr_upload,restr_uploadfrom,uploadfrom)
    VALUES (S.[date],
     COALESCE(@initialRate,TRY_CONVERT(decimal(18,4),S.cp_rate),TRY_CONVERT(decimal(18,4),S.prev_rate),CONVERT(decimal(18,4),0)),
     COALESCE(@initialBaseRate,TRY_CONVERT(decimal(18,4),S.cp_baserate),TRY_CONVERT(decimal(18,4),S.prev_baserate),CONVERT(decimal(18,4),0)),
            @ip,@system,@username,S.category_id,S.hotel_id,GETDATE(),S.planid,@value,GETDATE(),@username,0,1,0);";

        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
        command.Parameters.Add("@category", SqlDbType.NVarChar, 50).Value = categoryId;
        command.Parameters.Add("@plan", SqlDbType.NVarChar, 50).Value = planId;
        command.Parameters.Add("@date", SqlDbType.Date).Value = date;
        var initialRateParam = command.Parameters.Add("@initialRate", SqlDbType.Decimal);
        initialRateParam.Precision = 18; initialRateParam.Scale = 4;
        initialRateParam.Value = initialRate.HasValue ? initialRate.Value : DBNull.Value;
        var initialBaseParam = command.Parameters.Add("@initialBaseRate", SqlDbType.Decimal);
        initialBaseParam.Precision = 18; initialBaseParam.Scale = 4;
        initialBaseParam.Value = initialBaseRate.HasValue ? initialBaseRate.Value : DBNull.Value;
        command.Parameters.Add("@value", isBoolean ? SqlDbType.Bit : SqlDbType.Int).Value = value;
        command.Parameters.Add("@username", SqlDbType.NVarChar, 200).Value = userName ?? string.Empty;
        command.Parameters.Add("@system", SqlDbType.NVarChar, 200).Value = systemName ?? string.Empty;
        command.Parameters.Add("@ip", SqlDbType.NVarChar, 100).Value = ip ?? string.Empty;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ApplyBookingCutoffStateAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string hotelId,
        string categoryId,
        string planId,
        DateTime start,
        DateTime end,
        DateTime today,
        string userName,
        CancellationToken cancellationToken)
    {
        const string sql = @"
UPDATE dr
SET dr.stop_sell=NewState.NewStopSell,
    dr.cutoff_stop_sell=NewState.NewCutoffStopSell,
    dr.restr_upload=CASE WHEN ISNULL(dr.stop_sell,0)<>NewState.NewStopSell OR ISNULL(dr.cutoff_stop_sell,0)<>NewState.NewCutoffStopSell THEN 0 ELSE dr.restr_upload END,
    dr.restr_uploadfrom=1,
    dr.restr_updated_at=CASE WHEN ISNULL(dr.stop_sell,0)<>NewState.NewStopSell OR ISNULL(dr.cutoff_stop_sell,0)<>NewState.NewCutoffStopSell THEN GETDATE() ELSE dr.restr_updated_at END,
    dr.restr_updated_by=CASE WHEN ISNULL(dr.stop_sell,0)<>NewState.NewStopSell OR ISNULL(dr.cutoff_stop_sell,0)<>NewState.NewCutoffStopSell THEN @username ELSE dr.restr_updated_by END
FROM dbo.datesrates dr
OUTER APPLY
(
    SELECT TOP 1 ISNULL(p.booking_cutoff_enabled,0) AS enabled,TRY_CONVERT(int,p.booking_cutoff_days) AS days
    FROM dbo.plans p
    WHERE p.hotel_id=dr.hotel_id AND CONVERT(nvarchar(50),p.localplanid)=CONVERT(nvarchar(50),dr.planid)
    ORDER BY p.id DESC
) pc
OUTER APPLY
(
    SELECT TOP 1 TRY_CONVERT(int,anchor.cutoff_days) AS InheritedDays
    FROM dbo.datesrates anchor
    WHERE anchor.hotel_id=dr.hotel_id
      AND CONVERT(nvarchar(50),anchor.category_id)=CONVERT(nvarchar(50),dr.category_id)
      AND CONVERT(nvarchar(50),anchor.planid)=CONVERT(nvarchar(50),dr.planid)
      AND anchor.[date]<dr.[date]
      AND anchor.[date]>=DATEADD(DAY,-364,dr.[date])
      AND TRY_CONVERT(int,anchor.cutoff_days) BETWEEN 1 AND 365
      AND dr.[date]<DATEADD(DAY,TRY_CONVERT(int,anchor.cutoff_days),anchor.[date])
    ORDER BY anchor.[date] DESC, anchor.ID DESC
) inherited
CROSS APPLY
(
    SELECT CASE WHEN dr.cutoff_days IS NOT NULL THEN ISNULL(TRY_CONVERT(int,dr.cutoff_days),0)
                WHEN inherited.InheritedDays IS NOT NULL THEN inherited.InheritedDays
                WHEN ISNULL(pc.enabled,0)=1 THEN ISNULL(pc.days,0) ELSE 0 END AS EffectiveDays
) ec
CROSS APPLY
(
    SELECT CONVERT(bit,CASE WHEN ec.EffectiveDays>0 AND dr.[date]>=@today AND dr.[date]<=DATEADD(DAY,ec.EffectiveDays-1,@today) THEN 1 ELSE 0 END) AS ShouldClose
) cs
CROSS APPLY
(
    SELECT CONVERT(bit,CASE WHEN cs.ShouldClose=1 THEN 1 WHEN ISNULL(dr.cutoff_stop_sell,0)=1 THEN 0 ELSE ISNULL(dr.stop_sell,0) END) AS NewStopSell,
           CONVERT(bit,CASE WHEN cs.ShouldClose=1 AND (ISNULL(dr.cutoff_stop_sell,0)=1 OR ISNULL(dr.stop_sell,0)=0) THEN 1 ELSE 0 END) AS NewCutoffStopSell
) NewState
WHERE dr.hotel_id=@hotel AND CONVERT(nvarchar(50),dr.category_id)=@category AND CONVERT(nvarchar(50),dr.planid)=@plan
  AND dr.[date] BETWEEN @start AND @end;";

        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
        command.Parameters.Add("@category", SqlDbType.NVarChar, 50).Value = categoryId;
        command.Parameters.Add("@plan", SqlDbType.NVarChar, 50).Value = planId;
        command.Parameters.Add("@start", SqlDbType.Date).Value = start;
        command.Parameters.Add("@end", SqlDbType.Date).Value = end;
        command.Parameters.Add("@today", SqlDbType.Date).Value = today;
        command.Parameters.Add("@username", SqlDbType.NVarChar, 200).Value = userName ?? string.Empty;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ApplyManualStopSellStateAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string hotelId,
        string categoryId,
        string planId,
        DateTime start,
        DateTime end,
        DateTime today,
        bool manualClosed,
        string userName,
        CancellationToken cancellationToken)
    {
        const string sql = @"
UPDATE dr
SET dr.stop_sell=CONVERT(bit,CASE WHEN @manual=1 THEN 1 WHEN CutoffState.ShouldClose=1 THEN 1 ELSE 0 END),
    dr.cutoff_stop_sell=CONVERT(bit,CASE WHEN @manual=1 THEN 0 WHEN CutoffState.ShouldClose=1 THEN 1 ELSE 0 END),
    dr.restr_upload=0,dr.restr_uploadfrom=1,dr.restr_updated_at=GETDATE(),dr.restr_updated_by=@username
FROM dbo.datesrates dr
OUTER APPLY
(
    SELECT TOP 1 ISNULL(p.booking_cutoff_enabled,0) AS enabled,TRY_CONVERT(int,p.booking_cutoff_days) AS days
    FROM dbo.plans p
    WHERE p.hotel_id=dr.hotel_id AND CONVERT(nvarchar(50),p.localplanid)=CONVERT(nvarchar(50),dr.planid)
    ORDER BY p.id DESC
) pc
OUTER APPLY
(
    SELECT TOP 1 TRY_CONVERT(int,anchor.cutoff_days) AS InheritedDays
    FROM dbo.datesrates anchor
    WHERE anchor.hotel_id=dr.hotel_id
      AND CONVERT(nvarchar(50),anchor.category_id)=CONVERT(nvarchar(50),dr.category_id)
      AND CONVERT(nvarchar(50),anchor.planid)=CONVERT(nvarchar(50),dr.planid)
      AND anchor.[date]<dr.[date]
      AND anchor.[date]>=DATEADD(DAY,-364,dr.[date])
      AND TRY_CONVERT(int,anchor.cutoff_days) BETWEEN 1 AND 365
      AND dr.[date]<DATEADD(DAY,TRY_CONVERT(int,anchor.cutoff_days),anchor.[date])
    ORDER BY anchor.[date] DESC, anchor.ID DESC
) inherited
CROSS APPLY
(
    SELECT CASE WHEN dr.cutoff_days IS NOT NULL THEN ISNULL(TRY_CONVERT(int,dr.cutoff_days),0)
                WHEN inherited.InheritedDays IS NOT NULL THEN inherited.InheritedDays
                WHEN ISNULL(pc.enabled,0)=1 THEN ISNULL(pc.days,0) ELSE 0 END AS EffectiveDays
) ec
CROSS APPLY
(
    SELECT CONVERT(bit,CASE WHEN ec.EffectiveDays>0 AND dr.[date]>=@today AND dr.[date]<=DATEADD(DAY,ec.EffectiveDays-1,@today) THEN 1 ELSE 0 END) AS ShouldClose
) CutoffState
WHERE dr.hotel_id=@hotel AND CONVERT(nvarchar(50),dr.category_id)=@category AND CONVERT(nvarchar(50),dr.planid)=@plan
  AND dr.[date] BETWEEN @start AND @end;";

        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
        command.Parameters.Add("@category", SqlDbType.NVarChar, 50).Value = categoryId;
        command.Parameters.Add("@plan", SqlDbType.NVarChar, 50).Value = planId;
        command.Parameters.Add("@start", SqlDbType.Date).Value = start;
        command.Parameters.Add("@end", SqlDbType.Date).Value = end;
        command.Parameters.Add("@today", SqlDbType.Date).Value = today;
        command.Parameters.Add("@manual", SqlDbType.Bit).Value = manualClosed;
        command.Parameters.Add("@username", SqlDbType.NVarChar, 200).Value = userName ?? string.Empty;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private readonly record struct RestrictionDefinition(string Key, string DbColumn, string Label, bool IsBoolean, int Minimum, int Maximum);
    private readonly record struct RestrictionUiDefinition(string Key, string Label, bool IsBoolean, int Minimum, int Maximum);

    private static RestrictionDefinition? ResolveRestriction(string? key)
        => (key ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "min_stay_arrival" => new("min_stay_arrival", "min_los", "Min Stay Arrival", false, 1, 999),
            "min_stay_through" => new("min_stay_through", "min_stay_through", "Min Stay Through", false, 1, 999),
            "max_stay" => new("max_stay", "max_los", "Max Stay", false, 0, 999),
            "booking_cutoff" => new("booking_cutoff", "cutoff_days", "Booking Cutoff", false, 0, 365),
            "closed_to_arrival" => new("closed_to_arrival", "closed_to_arrival", "Closed To Arrival", true, 0, 1),
            "closed_to_departure" => new("closed_to_departure", "closed_to_departure", "Closed To Departure", true, 0, 1),
            "stop_sell" => new("stop_sell", "stop_sell", "Stop Sell", true, 0, 1),
            _ => null
        };

    private static bool TryDateRange(string? startText, string? endText, out DateTime start, out DateTime end)
    {
        start = default;
        end = default;
        if (!DateTime.TryParseExact(startText?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start) ||
            !DateTime.TryParseExact(endText?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end))
            return false;
        start = start.Date;
        end = end.Date;
        if (end < start) (start, end) = (end, start);
        return true;
    }

    private static HashSet<int> NormalizeDays(IEnumerable<int>? days)
    {
        var result = new HashSet<int>((days ?? Enumerable.Empty<int>()).Where(x => x is >= 0 and <= 6));
        if (result.Count == 0)
            result.UnionWith(new[] { 0, 1, 2, 3, 4, 5, 6 });
        return result;
    }

    private static IEnumerable<DateTime> EnumerateSelectedDates(DateTime start, DateTime end, ISet<int> days)
    {
        for (var date = start.Date; date <= end.Date; date = date.AddDays(1))
            if (days.Contains((int)date.DayOfWeek))
                yield return date;
    }

    private static string SummarizeStrings(IEnumerable<string> values)
    {
        var distinct = (values ?? Enumerable.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinct.Count == 0) return "—";
        return distinct.Count == 1 ? distinct[0] : "Mixed";
    }

    // Single-cell and Availability drag-range restrictions share this transactional
    // logger. No new tables, procedures, or triggers are required.
    private static async Task InsertRestrictionHistoryAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string hotelId,
        string userId,
        string userName,
        string systemName,
        string ip,
        string categoryId,
        string planId,
        DateTime start,
        DateTime end,
        ISet<int> days,
        RestrictionDefinition definition,
        int? intValue,
        bool? boolValue,
        bool bookingCutoffPlanDefault,
        CancellationToken cancellationToken)
    {
        var planName = planId;
        var roomName = categoryId;
        await using (var lookup = new SqlCommand(@"
SELECT TOP 1 cp.planname,cp.category
FROM dbo.category_plan cp
WHERE cp.hotel_id=@hotel AND cp.category_id=@category AND cp.localplanid=@plan;", connection, transaction))
        {
            lookup.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
            lookup.Parameters.Add("@category", SqlDbType.NVarChar, 50).Value = categoryId;
            lookup.Parameters.Add("@plan", SqlDbType.NVarChar, 50).Value = planId;
            await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                planName = Convert.ToString(reader["planname"]) ?? planId;
                roomName = Convert.ToString(reader["category"]) ?? categoryId;
            }
        }

        string[] names = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        var daysText = days.Count == 7 ? "All" : string.Join(",", days.OrderBy(x => x).Select(x => names[x]));
        await using var command = new SqlCommand(@"
INSERT INTO dbo.RestrictionUploadHistoryTB
(hotel_id,batch_id,created_at,user_id,updated_by,pc,ip,plan_id,plan_name,category_id,room_type,days_text,date_from,date_to,
 min_los,min_stay_through,max_los,cutoff_days,closed_to_arrival,closed_to_departure,stop_sell,clear_all)
VALUES
(@hotel,@batch,GETDATE(),@user,@updatedBy,@pc,@ip,@plan,@planName,@category,@room,@days,@from,@to,
 @minLos,@minThrough,@maxLos,@cutoff,@cta,@ctd,@stopSell,0);", connection, transaction);
        command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
        command.Parameters.Add("@batch", SqlDbType.UniqueIdentifier).Value = Guid.NewGuid();
        command.Parameters.Add("@user", SqlDbType.NVarChar, 50).Value = userId ?? string.Empty;
        command.Parameters.Add("@updatedBy", SqlDbType.NVarChar, 200).Value = userName ?? string.Empty;
        command.Parameters.Add("@pc", SqlDbType.NVarChar, 200).Value = systemName ?? string.Empty;
        command.Parameters.Add("@ip", SqlDbType.NVarChar, 100).Value = ip ?? string.Empty;
        command.Parameters.Add("@plan", SqlDbType.NVarChar, 50).Value = planId;
        command.Parameters.Add("@planName", SqlDbType.NVarChar, 200).Value = planName;
        command.Parameters.Add("@category", SqlDbType.NVarChar, 50).Value = categoryId;
        command.Parameters.Add("@room", SqlDbType.NVarChar, 200).Value = roomName;
        command.Parameters.Add("@days", SqlDbType.NVarChar, 100).Value = daysText;
        command.Parameters.Add("@from", SqlDbType.Date).Value = start.Date;
        command.Parameters.Add("@to", SqlDbType.Date).Value = end.Date;
        command.Parameters.Add("@minLos", SqlDbType.Int).Value = (object?)(definition.Key == "min_stay_arrival" ? intValue : null) ?? DBNull.Value;
        command.Parameters.Add("@minThrough", SqlDbType.Int).Value = (object?)(definition.Key == "min_stay_through" ? intValue : null) ?? DBNull.Value;
        command.Parameters.Add("@maxLos", SqlDbType.Int).Value = (object?)(definition.Key == "max_stay" ? intValue : null) ?? DBNull.Value;
        // NULL means "Plan Default" in datesrates. Store -1 ONLY in the history
        // table so the event remains queryable and can be displayed distinctly.
        command.Parameters.Add("@cutoff", SqlDbType.Int).Value = bookingCutoffPlanDefault
            ? -1 : (object?)(definition.Key == "booking_cutoff" ? intValue : null) ?? DBNull.Value;
        command.Parameters.Add("@cta", SqlDbType.Bit).Value = (object?)(definition.Key == "closed_to_arrival" ? boolValue : null) ?? DBNull.Value;
        command.Parameters.Add("@ctd", SqlDbType.Bit).Value = (object?)(definition.Key == "closed_to_departure" ? boolValue : null) ?? DBNull.Value;
        command.Parameters.Add("@stopSell", SqlDbType.Bit).Value = (object?)(definition.Key == "stop_sell" ? boolValue : null) ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string? ValidateBulkRestrictionRequest(
        BulkRestrictionUpdateModel? request,
        DateTime hotelToday,
        bool requireChange,
        out List<(DateTime Start, DateTime End)> parsedRanges,
        out HashSet<int> days)
    {
        parsedRanges = new List<(DateTime Start, DateTime End)>();
        days = new HashSet<int>();
        if (request == null) return "Invalid restriction request.";
        if (request.Plans == null || request.Plans.All(string.IsNullOrWhiteSpace)) return "Select at least one Rate Plan.";
        if (request.Rooms == null || request.Rooms.All(string.IsNullOrWhiteSpace)) return "Select at least one Room Type.";
        if (request.Ranges == null || request.Ranges.Count == 0) return "Add at least one Date Range.";
        if (request.Days == null || request.Days.Count == 0) return "Select at least one Applicable Day.";
        if (request.Days.Any(x => x < 0 || x > 6)) return "Applicable Days contain an invalid value.";
        days = new HashSet<int>(request.Days.Distinct());

        foreach (var range in request.Ranges)
        {
            if (range == null ||
                !DateTime.TryParseExact(range.Start?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
                !DateTime.TryParseExact(range.End?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
                return "Every Date Range must contain valid start and end dates.";

            start = start.Date;
            end = end.Date;
            if (end < start) return "Date Range end date cannot be earlier than its start date.";
            if (start < hotelToday.Date)
                return $"Date ranges cannot include past dates. Earliest allowed date is {hotelToday:dd/MM/yyyy}.";
            parsedRanges.Add((start, end));
        }

        if (request.ClearAll) return null;
        if (request.MinStayArrival.HasValue && request.MinStayArrival.Value < 1)
            return "Minimum Stay on Arrival must be 1 or greater.";
        if (request.MinStayThrough.HasValue && request.MinStayThrough.Value < 1)
            return "Minimum Stay Through must be 1 or greater.";
        if (request.MaxStay.HasValue && request.MaxStay.Value < 0)
            return "Maximum Stay cannot be negative.";

        var cutoffMode = NormalizeBulkCutoffMode(request.CutoffMode);
        if (cutoffMode is not ("None" or "PlanDefault" or "Disabled" or "Custom"))
            return "Booking Cutoff action is invalid.";
        if (cutoffMode == "Custom" && (!request.Cutoff.HasValue || request.Cutoff.Value < 1 || request.Cutoff.Value > 365))
            return "Custom Booking Cutoff must be a whole number from 1 to 365.";

        var largestMinimum = Math.Max(request.MinStayArrival ?? 0, request.MinStayThrough ?? 0);
        if (request.MaxStay.HasValue && request.MaxStay.Value > 0 && largestMinimum > 0 && request.MaxStay.Value < largestMinimum)
            return "Maximum Stay cannot be lower than the selected Minimum Stay.";

        if (!IsBulkStatus(request.ClosedToArrivalStatus)) return "Closed to Arrival status is invalid.";
        if (!IsBulkStatus(request.ClosedToDepartureStatus)) return "Closed to Departure status is invalid.";
        if (!IsBulkStatus(request.SellingStatus)) return "Selling Status is invalid.";

        if (requireChange)
        {
            var hasChange = request.MinStayArrival.HasValue || request.MinStayThrough.HasValue || request.MaxStay.HasValue ||
                            cutoffMode != "None" ||
                            !string.Equals(request.ClosedToArrivalStatus, "None", StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(request.ClosedToDepartureStatus, "None", StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(request.SellingStatus, "None", StringComparison.OrdinalIgnoreCase);
            if (!hasChange) return "Select at least one restriction to update.";
        }
        return null;
    }

    private static string NormalizeBulkCutoffMode(string? mode)
    {
        var value = (mode ?? "None").Trim();
        if (value.Equals("plandefault", StringComparison.OrdinalIgnoreCase)) return "PlanDefault";
        if (value.Equals("disabled", StringComparison.OrdinalIgnoreCase)) return "Disabled";
        if (value.Equals("custom", StringComparison.OrdinalIgnoreCase)) return "Custom";
        if (value.Equals("none", StringComparison.OrdinalIgnoreCase) || value.Length == 0) return "None";
        return value;
    }

    private static bool IsBulkStatus(string? value)
        => string.Equals(value, "None", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(value, "Open", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(value, "Closed", StringComparison.OrdinalIgnoreCase);

    private static bool? ParseBulkStatus(string? value, out bool update)
    {
        if (string.Equals(value, "Closed", StringComparison.OrdinalIgnoreCase))
        {
            update = true;
            return true;
        }
        if (string.Equals(value, "Open", StringComparison.OrdinalIgnoreCase))
        {
            update = true;
            return false;
        }
        update = false;
        return null;
    }

    private static string BulkStatusPreview(string? value, string closedText, string openText)
    {
        if (string.Equals(value, "Closed", StringComparison.OrdinalIgnoreCase)) return closedText;
        if (string.Equals(value, "Open", StringComparison.OrdinalIgnoreCase)) return openText;
        return "No Change";
    }

    private static DataTable BuildBulkRestrictionTable()
    {
        var data = new DataTable();
        data.Columns.Add("hotel_id", typeof(string));
        data.Columns.Add("date", typeof(DateTime));
        data.Columns.Add("category_id", typeof(string));
        data.Columns.Add("planid", typeof(string));
        data.Columns.Add("initial_rate", typeof(decimal));
        data.Columns.Add("initial_baserate", typeof(decimal));
        data.Columns.Add("min_los", typeof(int));
        data.Columns.Add("min_stay_through", typeof(int));
        data.Columns.Add("max_los", typeof(int));
        data.Columns.Add("cutoff_days", typeof(int));
        data.Columns.Add("closed_to_arrival", typeof(bool));
        data.Columns.Add("closed_to_departure", typeof(bool));
        data.Columns.Add("stop_sell", typeof(bool));
        data.Columns.Add("update_min_los", typeof(bool));
        data.Columns.Add("update_min_stay_through", typeof(bool));
        data.Columns.Add("update_max_los", typeof(bool));
        data.Columns.Add("update_cutoff_days", typeof(bool));
        data.Columns.Add("update_closed_to_arrival", typeof(bool));
        data.Columns.Add("update_closed_to_departure", typeof(bool));
        data.Columns.Add("update_stop_sell", typeof(bool));
        data.Columns.Add("username", typeof(string));
        data.Columns.Add("systemName", typeof(string));
        data.Columns.Add("ip", typeof(string));
        return data;
    }

    private static void SetNullable(DataRow row, string columnName, int? value)
        => row[columnName] = value.HasValue ? (object)value.Value : DBNull.Value;

    private static void SetNullable(DataRow row, string columnName, bool? value)
        => row[columnName] = value.HasValue ? (object)value.Value : DBNull.Value;

    private static async Task<string?> ValidateBulkRestrictionSelectionsAsync(
        SqlConnection connection,
        string hotelId,
        IReadOnlyCollection<string> planIds,
        IReadOnlyCollection<string> roomIds,
        CancellationToken cancellationToken)
    {
        var validPlans = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validRooms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string sql = @"
SELECT CONVERT(nvarchar(50),localplanid) AS id
FROM dbo.plans
WHERE hotel_id=@hotel AND ISNULL(inactive,0)=0;

SELECT DISTINCT CONVERT(nvarchar(50),category_id) AS category_id,
       CONVERT(nvarchar(50),localplanid) AS localplanid
FROM dbo.category_plan
WHERE hotel_id=@hotel;";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = DbText(reader["id"]).Trim();
            if (id.Length > 0) validPlans.Add(id);
        }
        if (await reader.NextResultAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var room = DbText(reader["category_id"]).Trim();
                var plan = DbText(reader["localplanid"]).Trim();
                if (room.Length > 0) validRooms.Add(room);
                if (room.Length > 0 && plan.Length > 0) validPairs.Add(room + "|" + plan);
            }
        }

        if (planIds.Any(x => !validPlans.Contains(x))) return "One or more selected rate plans are invalid for this hotel.";
        if (roomIds.Any(x => !validRooms.Contains(x))) return "One or more selected room types are invalid for this hotel.";
        foreach (var roomId in roomIds)
            foreach (var planId in planIds)
                if (!validPairs.Contains(roomId + "|" + planId))
                    return "One or more selected room type / rate plan combinations are not configured for this hotel.";
        return null;
    }

    private static async Task CreateBulkRestrictionTempTablesAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        const string sql = @"
CREATE TABLE #BulkRestrictionRows
(
    hotel_id NVARCHAR(50) NOT NULL,
    [date] DATE NOT NULL,
    category_id NVARCHAR(50) NOT NULL,
    planid NVARCHAR(50) NOT NULL,
    initial_rate DECIMAL(18,4) NULL,
    initial_baserate DECIMAL(18,4) NULL,
    min_los INT NULL,
    min_stay_through INT NULL,
    max_los INT NULL,
    cutoff_days INT NULL,
    closed_to_arrival BIT NULL,
    closed_to_departure BIT NULL,
    stop_sell BIT NULL,
    update_min_los BIT NOT NULL,
    update_min_stay_through BIT NOT NULL,
    update_max_los BIT NOT NULL,
    update_cutoff_days BIT NOT NULL,
    update_closed_to_arrival BIT NOT NULL,
    update_closed_to_departure BIT NOT NULL,
    update_stop_sell BIT NOT NULL,
    username NVARCHAR(200) NULL,
    systemName NVARCHAR(200) NULL,
    ip NVARCHAR(100) NULL
);

CREATE TABLE #BulkRestrictionMergeOut
(
    MergeAction NVARCHAR(10) NOT NULL
);";
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 30 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task BulkCopyRestrictionRowsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        DataTable data,
        CancellationToken cancellationToken)
    {
        using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction)
        {
            DestinationTableName = "#BulkRestrictionRows",
            BatchSize = Math.Min(5000, Math.Max(1, data.Rows.Count)),
            BulkCopyTimeout = 120
        };
        foreach (DataColumn column in data.Columns)
            bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        await bulk.WriteToServerAsync(data, cancellationToken);
    }

    private static async Task<(int Updated, int Inserted)> MergeBulkRestrictionRowsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        DateTime hotelToday,
        CancellationToken cancellationToken)
    {
        const string sql = @"
MERGE dbo.datesrates WITH (HOLDLOCK) AS T
USING
(
    SELECT S.*,cp.rate AS cp_rate,cp.baserate AS cp_baserate,prev.rate AS prev_rate,prev.baserate AS prev_baserate
    FROM #BulkRestrictionRows S
    OUTER APPLY
    (
        SELECT TOP 1 cp2.rate,cp2.baserate
        FROM dbo.category_plan cp2
        WHERE cp2.hotel_id=S.hotel_id
          AND CONVERT(nvarchar(50),cp2.category_id)=S.category_id
          AND CONVERT(nvarchar(50),cp2.localplanid)=S.planid
        ORDER BY cp2.ID DESC
    ) cp
    OUTER APPLY
    (
        SELECT TOP 1 dr2.rate,dr2.baserate
        FROM dbo.datesrates dr2
        WHERE dr2.hotel_id=S.hotel_id
          AND CONVERT(nvarchar(50),dr2.category_id)=S.category_id
          AND CONVERT(nvarchar(50),dr2.planid)=S.planid
          AND dr2.[date]<S.[date]
        ORDER BY dr2.[date] DESC
    ) prev
) AS S
ON T.hotel_id=S.hotel_id
AND CONVERT(nvarchar(50),T.category_id)=S.category_id
AND CONVERT(nvarchar(50),T.planid)=S.planid
AND T.[date]>=S.[date] AND T.[date]<DATEADD(day,1,S.[date])
WHEN MATCHED THEN UPDATE SET
    T.min_los=CASE WHEN S.update_min_los=1 THEN S.min_los ELSE T.min_los END,
    T.min_stay_through=CASE WHEN S.update_min_stay_through=1 THEN S.min_stay_through ELSE T.min_stay_through END,
    T.max_los=CASE WHEN S.update_max_los=1 THEN S.max_los ELSE T.max_los END,
    T.cutoff_days=CASE WHEN S.update_cutoff_days=1 THEN S.cutoff_days ELSE T.cutoff_days END,
    T.closed_to_arrival=CASE WHEN S.update_closed_to_arrival=1 THEN S.closed_to_arrival ELSE T.closed_to_arrival END,
    T.closed_to_departure=CASE WHEN S.update_closed_to_departure=1 THEN S.closed_to_departure ELSE T.closed_to_departure END,
    T.stop_sell=CASE WHEN S.update_stop_sell=1 THEN S.stop_sell ELSE T.stop_sell END,
    T.restr_updated_at=GETDATE(),T.restr_updated_by=S.username,T.currentdate=GETDATE(),
    T.username=S.username,T.systemName=S.systemName,T.ip=S.ip,T.restr_upload=0,T.restr_uploadfrom=1
WHEN NOT MATCHED THEN INSERT
    ([date],rate,baserate,ip,systemName,username,category_id,hotel_id,currentdate,planid,
     min_los,min_stay_through,max_los,cutoff_days,closed_to_arrival,closed_to_departure,stop_sell,
     restr_updated_at,restr_updated_by,restr_upload,restr_uploadfrom,uploadfrom)
VALUES
    (S.[date],
     COALESCE(S.initial_rate,TRY_CONVERT(decimal(18,4),S.cp_rate),TRY_CONVERT(decimal(18,4),S.prev_rate),CONVERT(decimal(18,4),0)),
     COALESCE(S.initial_baserate,TRY_CONVERT(decimal(18,4),S.cp_baserate),TRY_CONVERT(decimal(18,4),S.prev_baserate),CONVERT(decimal(18,4),0)),
     S.ip,S.systemName,S.username,S.category_id,S.hotel_id,GETDATE(),S.planid,
     CASE WHEN S.update_min_los=1 THEN S.min_los ELSE NULL END,
     CASE WHEN S.update_min_stay_through=1 THEN S.min_stay_through ELSE NULL END,
     CASE WHEN S.update_max_los=1 THEN S.max_los ELSE NULL END,
     CASE WHEN S.update_cutoff_days=1 THEN S.cutoff_days ELSE NULL END,
     CASE WHEN S.update_closed_to_arrival=1 THEN S.closed_to_arrival ELSE NULL END,
     CASE WHEN S.update_closed_to_departure=1 THEN S.closed_to_departure ELSE NULL END,
     CASE WHEN S.update_stop_sell=1 THEN S.stop_sell ELSE NULL END,
     GETDATE(),S.username,0,1,0)
OUTPUT $action INTO #BulkRestrictionMergeOut(MergeAction);

-- Keep Booking Cutoff and manual Stop Sell compatible with the existing Availability engine.
UPDATE dr
SET dr.stop_sell=FinalState.NewStopSell,
    dr.cutoff_stop_sell=FinalState.NewCutoffMarker,
    dr.restr_upload=CASE WHEN ISNULL(dr.stop_sell,0)<>FinalState.NewStopSell OR ISNULL(dr.cutoff_stop_sell,0)<>FinalState.NewCutoffMarker THEN 0 ELSE dr.restr_upload END,
    dr.restr_uploadfrom=1,
    dr.restr_updated_at=CASE WHEN ISNULL(dr.stop_sell,0)<>FinalState.NewStopSell OR ISNULL(dr.cutoff_stop_sell,0)<>FinalState.NewCutoffMarker THEN GETDATE() ELSE dr.restr_updated_at END,
    dr.restr_updated_by=CASE WHEN ISNULL(dr.stop_sell,0)<>FinalState.NewStopSell OR ISNULL(dr.cutoff_stop_sell,0)<>FinalState.NewCutoffMarker THEN R.username ELSE dr.restr_updated_by END
FROM dbo.datesrates dr
INNER JOIN #BulkRestrictionRows R
    ON R.hotel_id=dr.hotel_id
   AND R.category_id=CONVERT(nvarchar(50),dr.category_id)
   AND R.planid=CONVERT(nvarchar(50),dr.planid)
   AND dr.[date]>=R.[date] AND dr.[date]<DATEADD(day,1,R.[date])
OUTER APPLY
(
    SELECT TOP 1 ISNULL(p.booking_cutoff_enabled,0) AS enabled,TRY_CONVERT(int,p.booking_cutoff_days) AS days
    FROM dbo.plans p
    WHERE p.hotel_id=dr.hotel_id AND CONVERT(nvarchar(50),p.localplanid)=CONVERT(nvarchar(50),dr.planid)
    ORDER BY p.id DESC
) pc
OUTER APPLY
(
    SELECT TOP 1 TRY_CONVERT(int,anchor.cutoff_days) AS InheritedDays
    FROM dbo.datesrates anchor
    WHERE anchor.hotel_id=dr.hotel_id
      AND CONVERT(nvarchar(50),anchor.category_id)=CONVERT(nvarchar(50),dr.category_id)
      AND CONVERT(nvarchar(50),anchor.planid)=CONVERT(nvarchar(50),dr.planid)
      AND anchor.[date]<dr.[date]
      AND anchor.[date]>=DATEADD(DAY,-364,dr.[date])
      AND TRY_CONVERT(int,anchor.cutoff_days) BETWEEN 1 AND 365
      AND dr.[date]<DATEADD(DAY,TRY_CONVERT(int,anchor.cutoff_days),anchor.[date])
    ORDER BY anchor.[date] DESC, anchor.ID DESC
) inherited
CROSS APPLY
(
    SELECT CASE WHEN dr.cutoff_days IS NOT NULL THEN ISNULL(TRY_CONVERT(int,dr.cutoff_days),0)
                WHEN inherited.InheritedDays IS NOT NULL THEN inherited.InheritedDays
                WHEN ISNULL(pc.enabled,0)=1 THEN ISNULL(pc.days,0) ELSE 0 END AS EffectiveDays
) ec
CROSS APPLY
(
    SELECT CONVERT(bit,CASE WHEN ec.EffectiveDays>0 AND dr.[date]>=@today AND dr.[date]<DATEADD(DAY,ec.EffectiveDays,@today) THEN 1 ELSE 0 END) AS ShouldClose
) cutoffState
CROSS APPLY
(
    SELECT CONVERT(bit,CASE WHEN ISNULL(dr.cutoff_stop_sell,0)=1 THEN 0 ELSE ISNULL(dr.stop_sell,0) END) AS ExistingManualClosed
) manualState
CROSS APPLY
(
    SELECT
        CONVERT(bit,CASE
            WHEN R.update_stop_sell=1 AND ISNULL(R.stop_sell,0)=1 THEN 1
            WHEN R.update_stop_sell=1 AND ISNULL(R.stop_sell,0)=0 THEN cutoffState.ShouldClose
            WHEN R.update_cutoff_days=1 AND manualState.ExistingManualClosed=1 THEN 1
            WHEN R.update_cutoff_days=1 THEN cutoffState.ShouldClose
            ELSE ISNULL(dr.stop_sell,0)
        END) AS NewStopSell,
        CONVERT(bit,CASE
            WHEN R.update_stop_sell=1 AND ISNULL(R.stop_sell,0)=1 THEN 0
            WHEN R.update_stop_sell=1 AND ISNULL(R.stop_sell,0)=0 THEN cutoffState.ShouldClose
            WHEN R.update_cutoff_days=1 AND manualState.ExistingManualClosed=1 THEN 0
            WHEN R.update_cutoff_days=1 THEN cutoffState.ShouldClose
            ELSE ISNULL(dr.cutoff_stop_sell,0)
        END) AS NewCutoffMarker
) FinalState
WHERE R.update_cutoff_days=1 OR R.update_stop_sell=1;";

        await using (var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 180 })
        {
            command.Parameters.Add("@today", SqlDbType.Date).Value = hotelToday.Date;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        const string countSql = @"
SELECT
    SUM(CASE WHEN MergeAction='UPDATE' THEN 1 ELSE 0 END) AS UpdatedRows,
    SUM(CASE WHEN MergeAction='INSERT' THEN 1 ELSE 0 END) AS InsertedRows
FROM #BulkRestrictionMergeOut;";
        await using var countCommand = new SqlCommand(countSql, connection, transaction);
        await using var reader = await countCommand.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (0, 0);
        var updated = reader["UpdatedRows"] == DBNull.Value ? 0 : Convert.ToInt32(reader["UpdatedRows"], CultureInfo.InvariantCulture);
        var inserted = reader["InsertedRows"] == DBNull.Value ? 0 : Convert.ToInt32(reader["InsertedRows"], CultureInfo.InvariantCulture);
        return (updated, inserted);
    }

    private static async Task InsertBulkRestrictionHistoryAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string hotelId,
        string userId,
        string userName,
        string systemName,
        string ip,
        BulkRestrictionUpdateModel request,
        IReadOnlyDictionary<string, List<RestrictionTarget>> appliedTargets,
        IReadOnlyList<(DateTime Start, DateTime End)> ranges,
        ISet<int> days,
        Guid batchId,
        bool updateMinArrival,
        int? minArrival,
        bool updateMinThrough,
        int? minThrough,
        bool updateMaxStay,
        int? maxStay,
        bool updateCutoff,
        int? cutoffDays,
        bool updateCta,
        bool? cta,
        bool updateCtd,
        bool? ctd,
        bool updateStopSell,
        bool? stopSell,
        CancellationToken cancellationToken)
    {
        var planNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var roomNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using (var lookup = new SqlCommand(@"
SELECT CONVERT(nvarchar(50),localplanid) AS id,name FROM dbo.plans WHERE hotel_id=@hotel AND ISNULL(inactive,0)=0;
SELECT DISTINCT CONVERT(nvarchar(50),category_id) AS id,category FROM dbo.category_plan WHERE hotel_id=@hotel;", connection, transaction))
        {
            lookup.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId;
            await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = DbText(reader["id"]).Trim();
                if (id.Length > 0) planNames[id] = DbText(reader["name"]).Trim();
            }
            if (await reader.NextResultAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    var id = DbText(reader["id"]).Trim();
                    if (id.Length > 0) roomNames[id] = DbText(reader["category"]).Trim();
                }
            }
        }

        string[] dayNames = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        var daysText = days.Count == 7 ? "All" : string.Join(",", days.OrderBy(x => x).Select(x => dayNames[x]));
        const string sql = @"
INSERT INTO dbo.RestrictionUploadHistoryTB
(hotel_id,batch_id,created_at,user_id,updated_by,pc,ip,plan_id,plan_name,category_id,room_type,days_text,date_from,date_to,
 min_los,min_stay_through,max_los,cutoff_days,closed_to_arrival,closed_to_departure,stop_sell,clear_all)
VALUES
(@hotel,@batch,GETDATE(),@user,@updatedBy,@pc,@ip,@plan,@planName,@category,@room,@days,@from,@to,
 @minLos,@minThrough,@maxLos,@cutoff,@cta,@ctd,@stopSell,@clearAll);";
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 60 };
        command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50);
        command.Parameters.Add("@batch", SqlDbType.UniqueIdentifier);
        command.Parameters.Add("@user", SqlDbType.NVarChar, 50);
        command.Parameters.Add("@updatedBy", SqlDbType.NVarChar, 200);
        command.Parameters.Add("@pc", SqlDbType.NVarChar, 200);
        command.Parameters.Add("@ip", SqlDbType.NVarChar, 100);
        command.Parameters.Add("@plan", SqlDbType.NVarChar, 50);
        command.Parameters.Add("@planName", SqlDbType.NVarChar, 200);
        command.Parameters.Add("@category", SqlDbType.NVarChar, 50);
        command.Parameters.Add("@room", SqlDbType.NVarChar, 200);
        command.Parameters.Add("@days", SqlDbType.NVarChar, 100);
        command.Parameters.Add("@from", SqlDbType.Date);
        command.Parameters.Add("@to", SqlDbType.Date);
        command.Parameters.Add("@minLos", SqlDbType.Int);
        command.Parameters.Add("@minThrough", SqlDbType.Int);
        command.Parameters.Add("@maxLos", SqlDbType.Int);
        command.Parameters.Add("@cutoff", SqlDbType.Int);
        command.Parameters.Add("@cta", SqlDbType.Bit);
        command.Parameters.Add("@ctd", SqlDbType.Bit);
        command.Parameters.Add("@stopSell", SqlDbType.Bit);
        command.Parameters.Add("@clearAll", SqlDbType.Bit);

        foreach (var range in ranges)
        {
            foreach (var (roomId, targets) in appliedTargets)
            {
                foreach (var target in targets)
                {
                    var planId = target.Plan.PlanId;
                    command.Parameters["@hotel"].Value = hotelId;
                    command.Parameters["@batch"].Value = batchId;
                    command.Parameters["@user"].Value = userId ?? string.Empty;
                    command.Parameters["@updatedBy"].Value = userName ?? string.Empty;
                    command.Parameters["@pc"].Value = systemName ?? string.Empty;
                    command.Parameters["@ip"].Value = ip ?? string.Empty;
                    command.Parameters["@plan"].Value = planId;
                    command.Parameters["@planName"].Value = planNames.TryGetValue(planId, out var planName) ? planName : planId;
                    command.Parameters["@category"].Value = roomId;
                    command.Parameters["@room"].Value = roomNames.TryGetValue(roomId, out var roomName) ? roomName : roomId;
                    command.Parameters["@days"].Value = daysText;
                    command.Parameters["@from"].Value = range.Start;
                    command.Parameters["@to"].Value = range.End;
                    command.Parameters["@minLos"].Value = updateMinArrival ? (object?)minArrival ?? DBNull.Value : DBNull.Value;
                    command.Parameters["@minThrough"].Value = updateMinThrough ? (object?)minThrough ?? DBNull.Value : DBNull.Value;
                    command.Parameters["@maxLos"].Value = updateMaxStay ? (object?)maxStay ?? DBNull.Value : DBNull.Value;
                    command.Parameters["@cutoff"].Value = updateCutoff
                        ? (object?)cutoffDays ?? -1 // Plan default; marker only in history
                        : DBNull.Value;
                    command.Parameters["@cta"].Value = updateCta ? (object?)cta ?? DBNull.Value : DBNull.Value;
                    command.Parameters["@ctd"].Value = updateCtd ? (object?)ctd ?? DBNull.Value : DBNull.Value;
                    command.Parameters["@stopSell"].Value = updateStopSell ? (object?)stopSell ?? DBNull.Value : DBNull.Value;
                    command.Parameters["@clearAll"].Value = request.ClearAll;
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }
    }

    private async Task TryInsertBulkRestrictionActionLogAsync(
        string hotelId,
        string userId,
        string userName,
        string systemName,
        string ip,
        string action,
        string description,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await using var command = new SqlCommand(@"
INSERT INTO dbo.ActionLogTB
(hotel_id,module,action,description,user_id,username,systemName,ip,created_at)
VALUES
(@hotel,'Bulk Restrictions',@action,@description,@user,@username,@system,@ip,GETDATE());", connection);
            command.Parameters.Add("@hotel", SqlDbType.NVarChar, 50).Value = hotelId ?? string.Empty;
            command.Parameters.Add("@action", SqlDbType.NVarChar, 100).Value = action ?? string.Empty;
            command.Parameters.Add("@description", SqlDbType.NVarChar, -1).Value = description ?? string.Empty;
            command.Parameters.Add("@user", SqlDbType.NVarChar, 50).Value = userId ?? string.Empty;
            command.Parameters.Add("@username", SqlDbType.NVarChar, 200).Value = userName ?? string.Empty;
            command.Parameters.Add("@system", SqlDbType.NVarChar, 200).Value = systemName ?? string.Empty;
            command.Parameters.Add("@ip", SqlDbType.NVarChar, 100).Value = ip ?? string.Empty;
            await connection.OpenAsync(cancellationToken);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Bulk restriction action log could not be written for hotel {HotelId}.", hotelId);
        }
    }

    private static string BuildBulkRestrictionLogDescription(BulkRestrictionUpdateModel request, Guid batchId)
    {
        var plans = request.Plans == null ? string.Empty : string.Join(",", request.Plans.Take(50));
        var rooms = request.Rooms == null ? string.Empty : string.Join(",", request.Rooms.Take(50));
        var days = request.Days == null ? string.Empty : string.Join(",", request.Days.Distinct().OrderBy(x => x));
        return $"Batch={batchId} | Plans=[{plans}] | Rooms=[{rooms}] | Ranges={request.Ranges?.Count ?? 0} | Days=[{days}] | ClearAll={request.ClearAll} | IncludeDerived={request.ConfirmDerivedUpdate} | " +
               $"MinArrival={request.MinStayArrival?.ToString(CultureInfo.InvariantCulture) ?? "NoChange"} | " +
               $"MinThrough={request.MinStayThrough?.ToString(CultureInfo.InvariantCulture) ?? "NoChange"} | " +
               $"MaxStay={request.MaxStay?.ToString(CultureInfo.InvariantCulture) ?? "NoChange"} | " +
               $"CutoffMode={NormalizeBulkCutoffMode(request.CutoffMode)} | Cutoff={request.Cutoff?.ToString(CultureInfo.InvariantCulture) ?? ""} | " +
               $"CTA={request.ClosedToArrivalStatus} | CTD={request.ClosedToDepartureStatus} | StopSell={request.SellingStatus}";
    }

    private static string BuildRestrictionHistoryChanges(SqlDataReader reader)
    {
        if (reader["clear_all"] != DBNull.Value && Convert.ToBoolean(reader["clear_all"], CultureInfo.InvariantCulture))
            return "Clear all supported restrictions";

        var parts = new List<string>();
        if (reader["min_los"] != DBNull.Value) parts.Add("Min Arrival " + DbText(reader["min_los"]));
        if (reader["min_stay_through"] != DBNull.Value) parts.Add("Min Through " + DbText(reader["min_stay_through"]));
        if (reader["max_los"] != DBNull.Value) parts.Add("Max Stay " + DbText(reader["max_los"]));
        if (reader["cutoff_days"] != DBNull.Value)
        {
            var cutoff = Convert.ToInt32(reader["cutoff_days"], CultureInfo.InvariantCulture);
            parts.Add(cutoff == -1 ? "Cutoff Plan Default"
                : cutoff == 0 ? "Cutoff Disabled" : "Cutoff " + cutoff.ToString(CultureInfo.InvariantCulture) + "d");
        }
        if (reader["closed_to_arrival"] != DBNull.Value)
            parts.Add(Convert.ToBoolean(reader["closed_to_arrival"], CultureInfo.InvariantCulture) ? "CTA Closed" : "CTA Open");
        if (reader["closed_to_departure"] != DBNull.Value)
            parts.Add(Convert.ToBoolean(reader["closed_to_departure"], CultureInfo.InvariantCulture) ? "CTD Closed" : "CTD Open");
        if (reader["stop_sell"] != DBNull.Value)
            parts.Add(Convert.ToBoolean(reader["stop_sell"], CultureInfo.InvariantCulture) ? "Stop Sell" : "Open for Sale");
        return parts.Count == 0 ? "Restriction update" : string.Join(" · ", parts);
    }

    private static string DbText(object value)
        => value == null || value == DBNull.Value ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    private static string FormatDbDate(object value)
    {
        if (value == null || value == DBNull.Value) return string.Empty;
        if (value is DateTime date) return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return DateTime.TryParse(DbText(value), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : DbText(value);
    }

    private static string FormatDbTime(object value)
    {
        if (value == null || value == DBNull.Value) return string.Empty;
        if (value is TimeSpan span) return span.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        if (value is DateTime date) return date.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return DbText(value);
    }

    private static string FormatDbDateTime(object value)
    {
        if (value == null || value == DBNull.Value) return string.Empty;
        if (value is DateTime date) return date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return DateTime.TryParse(DbText(value), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : DbText(value);
    }


    private static bool TryParseBoolean(string? value, out bool result)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is "1" or "true" or "closed" or "yes" or "on") { result = true; return true; }
        if (normalized is "0" or "false" or "open" or "no" or "off") { result = false; return true; }
        result = false; return false;
    }

    private static decimal ToDecimal(object value)
        => value == null || value == DBNull.Value ? 0m : Convert.ToDecimal(value, CultureInfo.InvariantCulture);

    private static bool ToBool(object value)
        => value != null && value != DBNull.Value && Convert.ToBoolean(value, CultureInfo.InvariantCulture);

    private static int? ToNullableInt(object value)
        => value == null || value == DBNull.Value || string.IsNullOrWhiteSpace(Convert.ToString(value, CultureInfo.InvariantCulture))
            ? null
            : Convert.ToInt32(value, CultureInfo.InvariantCulture);

    private static bool? ToNullableBool(object value)
        => value == null || value == DBNull.Value ? null : Convert.ToBoolean(value, CultureInfo.InvariantCulture);

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
            throw new InvalidOperationException("ConnectionStrings:con is not configured.");
    }
}
