using System.Text.Json;

namespace Nocturne.API.Tests.Integration.Parity;

/// <summary>
/// The requests on which Nocturne deliberately answers differently from Nightscout 15.0.9, each
/// with its reason. <see cref="ParityTestBase"/> does not compare a whole-body divergence with
/// Nightscout; it asserts the status and body kind Nocturne answers with instead, so it stays
/// tested. A divergence that names <see cref="Divergence.IgnoredPaths"/> is compared with Nightscout
/// as any request is, except for those paths.
/// </summary>
/// <remarks>
/// Six kinds: Nightscout has no such route (A), Nightscout fails with a 500 (B), Nocturne
/// accepts or validates input Nightscout treats otherwise, which is out of scope for #1746 (C),
/// Nightscout answers a bug's output Nocturne does not reproduce (D), Nocturne answers
/// deliberately otherwise, marked NIGHTSCOUT-COMPAT in source (E), and Nightscout
/// calculates with a default Nocturne does not have (F).
/// A difference confined to named fields is a field-level divergence (<see cref="Fields"/>); one that
/// is the whole answer (a status, a missing route, a different list) is a whole-body divergence.
/// A difference that is a Nocturne bug belongs in <c>tests/quarantine.txt</c>, not here.
/// </remarks>
public static class ParityDivergences
{
    private const string NoNightscoutRoute =
        "(A) Nightscout 15.0.9 has no such route (404); Nocturne serves it.";

    private const string NoV3Bulk =
        "(A) Nightscout 15.0.9's v3 has no bulk create (404).";

    private const string ReadableByWorld =
        "(A) Nightscout 15.0.9's AUTH_DEFAULT_ROLES=readable raises a 'readable by world' admin notice; a Nocturne tenant host serves no anonymous reads, so it has none.";

    private const string AdminNotifiesNoCredential =
        "(E) Nightscout 15.0.9 answers 200 with an empty list and the count of the admin notices to a request with no credential; Nocturne answers 401, because a tenant host serves no anonymous reads and no client is known that needs the count.";

    private const string InternalServerError =
        "(B) Nightscout 15.0.9 answers 500 (Internal Server Error) here.";

    private const string AlexaNoRequest =
        "(B) Nightscout 15.0.9 answers 500 here: it reads req.body.request.type of a body with no request (lib/api/alexa/index.js).";

    private const string SliceMongoError =
        "(B) Nightscout 15.0.9 answers 500 (Mongo Error) here.";

    private const string SliceEmptyList =
        "(E) NIGHTSCOUT-COMPAT departure: Nightscout 15.0.9 answers [] for entries/sgv, a slice on the sgv field; Nocturne serves the entries the request asks for.";

    private const string CountUnknownStorage =
        "(E) NIGHTSCOUT-COMPAT departure: Nightscout 15.0.9 counts entries for an unknown storage (prep_storage in lib/api/entries/index.js); Nocturne answers 400, because a storage it does not hold has nothing to count and the request is wrong.";

    private const string BasalNaN =
        "(D) Nightscout 15.0.9 speaks \"Your current basal is NaN units per hour and you have 0 units of insulin on board\" in the full status; Nocturne omits the basal sentence and says \"no insulin on board\" for zero.";

    private const string V3Tolerant =
        "(C) Nightscout 15.0.9 rejects the payload (missing app/date/body); Nocturne accepts it. Out of scope for #1746, behaviour unchanged; strict v3 validation to be decided separately.";

    private const string V3TolerantSkip =
        "(C) Nightscout 15.0.9 rejects an out-of-tolerance skip (400); Nocturne tolerates it. Out of scope for #1746, behaviour unchanged.";

    private const string V3ProfileOrder =
        "(C) A chosen difference: Nightscout 15.0.9 orders a v3 profile search that names no sort by identifier, a hash of device and date; Nocturne orders it by start time, oldest first, which a reader can follow.";

    private const string SummaryHoursValidated =
        "(C) Nocturne rejects an invalid hours value (400) where Nightscout 15.0.9 answers an empty summary. Out of scope for #1746, behaviour unchanged.";

    private const string BwpWizardError =
        "(E) NIGHTSCOUT-COMPAT safety departure: on a bolus wizard error Nocturne omits bolusEstimateDisplay, outcomeDisplay, displayIOB, effectDisplay and displayLine from bwp, as the Pebble endpoint omits bwp and bwpo, where Nightscout 15.0.9 sends a \"BWP: 0U\" preview (lib/plugins/boluswizardpreview.js).";

    private const string NoInsulinActionTime =
        "(F) Nightscout 15.0.9 reads insulin on board at a 3 hour DIA when no profile sets one; with no insulin action time, Nocturne leaves iob out and the bolus wizard reports the missing IOB as a second error beside the missing profile, as Nightscout does with its iob plugin off, where Nightscout lists only the missing profile. The bwp display fields are omitted on that error too (E: see BwpWizardError).";

    private const string ProfileNothingToWrite =
        "(C) Nightscout 15.0.9 refuses the payload (missing app/date/body, 400); Nocturne does not require app or date, and refuses a single document with no store to write instead (400, NIGHTSCOUT-COMPAT, #6107), so both answer 400 with different error bodies.";

    private const string UndatedDeviceIob =
        "(E) NIGHTSCOUT-COMPAT safety departure: Nightscout 15.0.9 dates a device IOB with no time of its own at the time of the request (moment(undefined) in fromDeviceStatus of lib/plugins/iob.js), so an undated IOB of an old status sorts as the newest and looks current; Nocturne dates it by its status, as Nightscout already dates an undated COB, so the dated IOB of a newer status holds.";

    private const string RefusedTokenOnStatus =
        "(E) NIGHTSCOUT-COMPAT: Nightscout 15.0.9 answers 401 to a wrong token on v1 status only where AUTH_DEFAULT_ROLES gives an anonymous caller nothing, and this one runs with readable (200). A Nocturne tenant host never gives an anonymous caller data, so it answers as the first does.";

    private const string V2ErrorFormat =
        "(E) A path v2 answers itself keeps the general web error format (application/problem+json) for a 401, where Nightscout 15.0.9 answers its v1 body {status, message, description}.";

    private const string SecretInBody =
        "(E) NIGHTSCOUT-COMPAT departure: Nightscout 15.0.9 signs a request in with a secret or token of its body (lib/authorization/index.js); Nocturne reads no credential from a body, so it answers 401 and stores nothing (UploadedCredentials).";

    private const string SecretStored =
        "(E) NIGHTSCOUT-COMPAT departure: Nightscout 15.0.9 removes the secret of a body only when neither the header nor the query has one, so with the header it stores and serves it; Nocturne always removes it (UploadedCredentials).";

    private const string RoleWithNoPermission =
        "(E) Nightscout 15.0.9 creates a subject whose roles are only status-only or denied, and its token reads the status page or nothing. Nocturne has no permission for the status page alone and a token needs at least one, so it answers 400 with the reason.";

    /// <summary>A divergence: the test and request it applies to, and what Nocturne answers.</summary>
    /// <param name="Test">The test, as <c>{version}.{class}.{method}</c>.</param>
    /// <param name="Request">
    /// The method and path, without the query. A trailing <c>*</c> matches any rest of the path, for
    /// a path carrying today's date or a timestamp.
    /// </param>
    /// <param name="Status">The status Nocturne answers with.</param>
    /// <param name="Body">The JSON kind of Nocturne's body.</param>
    /// <param name="Reason">Why Nocturne does not match Nightscout here.</param>
    /// <param name="IgnoredPaths">
    /// The body paths a field-level divergence leaves out of the comparison, each from the root as
    /// <c>Body.a.b</c>. Null for a whole-body divergence, which is not compared at all.
    /// </param>
    public sealed record Divergence(
        string Test, string Request, int Status, JsonValueKind Body, string Reason,
        IReadOnlyList<string>? IgnoredPaths = null);

    private static Divergence Fields(string test, string request, string reason, params string[] paths) =>
        new(test, request, 200, JsonValueKind.Object, reason, paths);

    private static readonly string[] BwpDisplayPaths =
    [
        "Body.bwp.bolusEstimateDisplay",
        "Body.bwp.outcomeDisplay",
        "Body.bwp.displayIOB",
        "Body.bwp.effectDisplay",
        "Body.bwp.displayLine",
    ];

    public static readonly IReadOnlyList<Divergence> All =
    [
        new("V1.AlexaParityTests.PostAlexa_InvalidRequest_ReturnsSameShape", "POST /api/v1/alexa", 200, JsonValueKind.String, AlexaNoRequest),
        new("V1.AlexaParityTests.PostAlexa_IntentRequest_NSStatus_ReturnsSameShape", "POST /api/v1/alexa", 200, JsonValueKind.Object, BasalNaN),
        new("V1.CountParityTests.CountGeneric_InvalidStorage_ReturnsSameShape", "GET /api/v1/count/nonexistent/where", 400, JsonValueKind.Object, CountUnknownStorage),
        new("V1.FoodParityTests.DeleteFood_ByCategory_ReturnsSameShape", "DELETE /api/v1/food", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIobHourly_Empty_ReturnsSameShape", "GET /api/v1/iob/hourly", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIobHourly_With24Hours_ReturnsSameShape", "GET /api/v1/iob/hourly", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIobHourly_WithData_ReturnsSameShape", "GET /api/v1/iob/hourly", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIobHourly_WithHours_ReturnsSameShape", "GET /api/v1/iob/hourly", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIobTreatments_Empty_ReturnsSameShape", "GET /api/v1/iob/treatments", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIobTreatments_WithCount_ReturnsSameShape", "GET /api/v1/iob/treatments", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIobTreatments_WithData_ReturnsSameShape", "GET /api/v1/iob/treatments", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIob_Empty_ReturnsSameShape", "GET /api/v1/iob", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIob_NoProfile_ReturnsSameShape", "GET /api/v1/iob", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIob_WithCount_ReturnsSameShape", "GET /api/v1/iob", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIob_WithData_ReturnsSameShape", "GET /api/v1/iob", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.IobParityTests.GetIob_ZeroInsulin_ReturnsSameShape", "GET /api/v1/iob", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.NotificationsParityTests.DeleteAdminNotifies_ByGroup_ReturnsSameShape", "DELETE /api/v1/adminnotifies", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.NotificationsParityTests.GetAdminNotifies_Empty_ReturnsSameShape", "GET /api/v1/adminnotifies", 200, JsonValueKind.Object, ReadableByWorld),
        new("V1.NotificationsParityTests.GetAdminNotifies_WithData_ReturnsSameShape", "GET /api/v1/adminnotifies", 200, JsonValueKind.Object, ReadableByWorld),
        new("V1.NotificationsParityTests.GetAdminNotifies_WithNoCredential_ReturnsSameShape", "GET /api/v1/adminnotifies", 401, JsonValueKind.Object, AdminNotifiesNoCredential),
        new("V1.NotificationsParityTests.PostAdminNotify_Empty_ReturnsSameShape", "POST /api/v1/adminnotifies", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.NotificationsParityTests.PostAdminNotify_MissingTitle_ReturnsSameShape", "POST /api/v1/adminnotifies", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.NotificationsParityTests.PostAdminNotify_Persistent_ReturnsSameShape", "POST /api/v1/adminnotifies", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.NotificationsParityTests.PostAdminNotify_Simple_ReturnsSameShape", "POST /api/v1/adminnotifies", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.NotificationsParityTests.PostAdminNotify_WithGroup_ReturnsSameShape", "POST /api/v1/adminnotifies", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V1.ProfileParityTests.GetProfile_NonExistentId_ReturnsSameShape", "GET /api/v1/profile/nonexistent123", 200, JsonValueKind.Array, NoNightscoutRoute),
        new("V1.StatusParityTests.GetStatus_WrongToken_IsRefused", "GET /api/v1/status.json", 401, JsonValueKind.Object, RefusedTokenOnStatus),
        new("V1.TimeQueryParityTests.GetSliceWithPrefix_ReturnsSameShape", "GET /api/v1/slice/entries/date/sgv/*", 200, JsonValueKind.Array, SliceMongoError),
        new("V1.TimeQueryParityTests.GetSliceWithRegex_ReturnsSameShape", "GET /api/v1/slice/entries/date/sgv/*", 200, JsonValueKind.Array, SliceMongoError),
        new("V1.TimeQueryParityTests.GetSliceWithType_EntriesDateMbg_ReturnsSameShape", "GET /api/v1/slice/entries/date/mbg", 200, JsonValueKind.Array, SliceMongoError),
        new("V1.TimeQueryParityTests.GetSliceWithType_EntriesDateSgv_ReturnsSameShape", "GET /api/v1/slice/entries/date/sgv", 200, JsonValueKind.Array, SliceMongoError),
        new("V1.TimeQueryParityTests.GetSlice_EntriesDate_ReturnsSameShape", "GET /api/v1/slice/entries/date", 200, JsonValueKind.Array, SliceMongoError),
        new("V1.TimeQueryParityTests.GetSlice_EntriesSgv_ReturnsSameShape", "GET /api/v1/slice/entries/sgv", 200, JsonValueKind.Array, SliceEmptyList),
        new("V1.TimeQueryParityTests.GetSlice_InvalidStorage_ReturnsSameShape", "GET /api/v1/slice/nonexistent/date", 400, JsonValueKind.String, SliceMongoError),
        new("V1.TimeQueryParityTests.GetSlice_TreatmentsCreatedAt_ReturnsSameShape", "GET /api/v1/slice/treatments/created_at", 200, JsonValueKind.Array, SliceMongoError),
        new("V1.TimeQueryParityTests.GetSlice_WithCount_ReturnsSameShape", "GET /api/v1/slice/entries/date", 200, JsonValueKind.Array, SliceMongoError),
        new("V1.TreatmentsParityTests.PostTreatment_SecretOnlyInBody_IsRefused", "POST /api/v1/treatments", 401, JsonValueKind.Object, SecretInBody),
        new("V1.TreatmentsParityTests.GetTreatments_UploadedWithCredentials_ReturnsSameShape", "GET /api/v1/treatments", 200, JsonValueKind.Array, SecretStored, ["Body[0].secret"]),
        new("V2.AuthorizationParityTests.RequestToken_Unknown_IsRefused", "GET /api/v2/authorization/request/*", 401, JsonValueKind.Object, V2ErrorFormat),
        new("V2.AuthorizationParityTests.PostSubject_WithOnlyDenied_IsRefused", "POST /api/v2/authorization/subjects", 400, JsonValueKind.Object, RoleWithNoPermission),
        new("V2.AuthorizationParityTests.PostSubject_WithOnlyStatusOnly_IsRefused", "POST /api/v2/authorization/subjects", 400, JsonValueKind.Object, RoleWithNoPermission),
        new("V2.DDataParityTests.GetDDataAt_FutureTimestamp_ReturnsSameShape", "GET /api/v2/ddata/at/*", 400, JsonValueKind.Object, InternalServerError),
        new("V2.DDataParityTests.GetDDataAt_InvalidTimestamp_ReturnsSameShape", "GET /api/v2/ddata/at/invalid", 400, JsonValueKind.Object, InternalServerError),
        new("V2.DDataParityTests.GetDDataAt_UnixTimestamp_ReturnsSameShape", "GET /api/v2/ddata/at/*", 200, JsonValueKind.Object, InternalServerError),
        new("V2.DDataParityTests.GetDData_Empty_ReturnsSameShape", "GET /api/v2/ddata", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.DDataParityTests.GetDData_WithAllDataTypes_ReturnsSameShape", "GET /api/v2/ddata", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.DDataParityTests.GetDData_WithDeviceStatus_ReturnsSameShape", "GET /api/v2/ddata", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.DDataParityTests.GetDData_WithEntries_ReturnsSameShape", "GET /api/v2/ddata", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.DDataParityTests.GetDData_WithProfile_ReturnsSameShape", "GET /api/v2/ddata", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.DDataParityTests.GetDData_WithTreatments_ReturnsSameShape", "GET /api/v2/ddata", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.DDataParityTests.GetRawDData_Empty_ReturnsSameShape", "GET /api/v2/ddata/raw", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.DDataParityTests.GetRawDData_WithData_ReturnsSameShape", "GET /api/v2/ddata/raw", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.DDataParityTests.GetRawDData_WithTimestamp_ReturnsSameShape", "GET /api/v2/ddata/raw", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.LoopParityTests.GetLoopStatus_ReturnsSameShape", "GET /api/v2/loop/status", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.NotificationsParityTests.GetNotificationStatus_ReturnsSameShape", "GET /api/v2/notifications/status", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.NotificationsParityTests.PostNotification_Empty_ReturnsSameShape", "POST /api/v2/notifications", 400, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.NotificationsParityTests.PostNotification_HighLevel_ReturnsSameShape", "POST /api/v2/notifications", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.NotificationsParityTests.PostNotification_InvalidLevel_ReturnsSameShape", "POST /api/v2/notifications", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.NotificationsParityTests.PostNotification_MissingMessage_ReturnsSameShape", "POST /api/v2/notifications", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.NotificationsParityTests.PostNotification_MissingTitle_ReturnsSameShape", "POST /api/v2/notifications", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.NotificationsParityTests.PostNotification_Simple_ReturnsSameShape", "POST /api/v2/notifications", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.NotificationsParityTests.PostNotification_WithGroup_ReturnsSameShape", "POST /api/v2/notifications", 200, JsonValueKind.Object, NoNightscoutRoute),
        new("V2.NotificationsParityTests.PostNotification_WithPlugin_ReturnsSameShape", "POST /api/v2/notifications", 200, JsonValueKind.Object, NoNightscoutRoute),
        Fields("V2.PropertiesParityTests.GetAllProperties_Empty_ReturnsSameShape", "GET /api/v2/properties", BwpWizardError, BwpDisplayPaths),
        Fields("V2.PropertiesParityTests.GetAllProperties_Pretty_ReturnsSameShape", "GET /api/v2/properties", BwpWizardError, BwpDisplayPaths),
        Fields("V2.PropertiesParityTests.GetSpecificProperty_EmptyPath_ReturnsSameShape", "GET /api/v2/properties/", BwpWizardError, BwpDisplayPaths),
        Fields("V2.PropertiesParityTests.GetAllProperties_WithData_ReturnsSameShape", "GET /api/v2/properties", NoInsulinActionTime, "Body.iob", "Body.bwp"),
        Fields("V2.PropertiesParityTests.GetSpecificProperty_Iob_WithAnUndatedDeviceIobOfAnOlderStatus_TakesTheDatedOne", "GET /api/v2/properties/iob", UndatedDeviceIob, "Body.iob"),
        new("V2.SummaryParityTests.GetSummary_InvalidHours_Negative_ReturnsSameShape", "GET /api/v2/summary", 400, JsonValueKind.Object, SummaryHoursValidated),
        new("V2.SummaryParityTests.GetSummary_InvalidHours_String_ReturnsSameShape", "GET /api/v2/summary", 400, JsonValueKind.Object, SummaryHoursValidated),
        new("V2.SummaryParityTests.GetSummary_InvalidHours_Zero_ReturnsSameShape", "GET /api/v2/summary", 400, JsonValueKind.Object, SummaryHoursValidated),
        new("V3.EntriesParityTests.BulkCreate_Empty_ReturnsSameShape", "POST /api/v3/entries/bulk", 400, JsonValueKind.Object, NoV3Bulk),
        new("V3.EntriesParityTests.BulkCreate_MixedTypes_ReturnsSameShape", "POST /api/v3/entries/bulk", 201, JsonValueKind.Array, NoV3Bulk),
        new("V3.EntriesParityTests.BulkCreate_ReturnsSameShape", "POST /api/v3/entries/bulk", 201, JsonValueKind.Array, NoV3Bulk),
        new("V3.EntriesParityTests.Create_Empty_ReturnsSameShape", "POST /api/v3/entries", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.EntriesParityTests.Create_Invalid_ReturnsSameShape", "POST /api/v3/entries", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.EntriesParityTests.Create_Mbg_ReturnsSameShape", "POST /api/v3/entries", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.EntriesParityTests.Create_Single_ReturnsSameShape", "POST /api/v3/entries", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.EntriesParityTests.Create_WithAllFields_ReturnsSameShape", "POST /api/v3/entries", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.EntriesParityTests.Search_InvalidSkip_ReturnsSameShape", "GET /api/v3/entries", 200, JsonValueKind.Object, V3TolerantSkip),
        new("V3.ProfileParityTests.Create_Empty_ReturnsSameShape", "POST /api/v3/profile", 400, JsonValueKind.Object, ProfileNothingToWrite),
        new("V3.ProfileParityTests.Create_MissingStore_ReturnsSameShape", "POST /api/v3/profile", 400, JsonValueKind.Object, ProfileNothingToWrite),
        new("V3.ProfileParityTests.Create_Simple_ReturnsSameShape", "POST /api/v3/profile", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.ProfileParityTests.Create_WithMmol_ReturnsSameShape", "POST /api/v3/profile", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.ProfileParityTests.Create_WithMultipleTimePeriods_ReturnsSameShape", "POST /api/v3/profile", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.ProfileParityTests.Search_DefaultOrder_ReturnsSameShape", "GET /api/v3/profile", 200, JsonValueKind.Object, V3ProfileOrder),
        new("V3.TreatmentsParityTests.BulkCreate_Empty_ReturnsSameShape", "POST /api/v3/treatments/bulk", 400, JsonValueKind.Object, NoV3Bulk),
        new("V3.TreatmentsParityTests.BulkCreate_ReturnsSameShape", "POST /api/v3/treatments/bulk", 201, JsonValueKind.Array, NoV3Bulk),
        new("V3.TreatmentsParityTests.Create_Bolus_ReturnsSameShape", "POST /api/v3/treatments", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.TreatmentsParityTests.Create_Empty_ReturnsSameShape", "POST /api/v3/treatments", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.TreatmentsParityTests.Create_InvalidEventType_ReturnsSameShape", "POST /api/v3/treatments", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.TreatmentsParityTests.Create_MealBolus_ReturnsSameShape", "POST /api/v3/treatments", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.TreatmentsParityTests.Create_Note_ReturnsSameShape", "POST /api/v3/treatments", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.TreatmentsParityTests.Create_ProfileSwitch_ReturnsSameShape", "POST /api/v3/treatments", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.TreatmentsParityTests.Create_SensorStart_ReturnsSameShape", "POST /api/v3/treatments", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.TreatmentsParityTests.Create_SiteChange_ReturnsSameShape", "POST /api/v3/treatments", 201, JsonValueKind.Object, V3Tolerant),
        new("V3.TreatmentsParityTests.Create_TempBasal_ReturnsSameShape", "POST /api/v3/treatments", 201, JsonValueKind.Object, V3Tolerant),
    ];

    /// <summary>The divergence covering <paramref name="request"/> in <paramref name="test"/>, if any.</summary>
    public static Divergence? Find(string test, string request) =>
        All.FirstOrDefault(d => d.Test == test && (d.Request.EndsWith('*')
            ? request.StartsWith(d.Request[..^1], StringComparison.Ordinal)
            : d.Request == request));
}
