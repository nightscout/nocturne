using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Extensions;
using Nocturne.API.Filters;
using Nocturne.API.Helpers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Controllers.V3;

/// <summary>
/// Base controller for V3 API endpoints providing common V3 functionality.
/// Implements pagination, field selection, sorting, filtering, and ETag support
/// as defined by the Nightscout API v3 specification.
/// </summary>
/// <typeparam name="T">The domain model type this controller operates on.</typeparam>
/// <seealso cref="IDocumentProcessingService"/>
/// <seealso cref="V3QueryParameters"/>
/// <seealso cref="V3CollectionResponse{T}"/>
/// <seealso cref="V3FilterCriteria"/>
[ApiController]
[V3ParameterExceptionFilter]
[HistoryClampHeader]
public abstract class BaseV3Controller<T> : ControllerBase
    where T : class
{
    protected readonly IDocumentProcessingService _documentProcessingService;
    protected readonly ILogger _logger;

    /// <summary>
    /// The most documents a V3 search returns, and the page size when no <c>limit</c> is given,
    /// as Nightscout's <c>API3_MAX_LIMIT</c> does.
    /// </summary>
    protected const int MaxLimit = 1_000;

    private static readonly JsonSerializerOptions DocumentOptions = NightscoutJsonOptions.Create();

    private static readonly JsonSerializerOptions FilterOptions = new(DocumentOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        TypeInfoResolver = DocumentOptions.TypeInfoResolver!.WithAddedModifier(FoodAmounts.WriteAll),
    };

    /// <summary>
    /// Initializes the base V3 controller with shared services.
    /// </summary>
    /// <param name="documentProcessingService">Service for processing incoming documents (entries, treatments, etc.).</param>
    /// <param name="logger">Logger instance for the derived controller.</param>
    protected BaseV3Controller(
        IDocumentProcessingService documentProcessingService,
        ILogger logger
    )
    {
        _documentProcessingService = documentProcessingService;
        _logger = logger;
    }

    /// <summary>
    /// Parse V3 query parameters from the request, including limit, offset, fields, sort and filter.
    /// </summary>
    /// <returns>Parsed <see cref="V3QueryParameters"/> populated from the current request's query string.</returns>
    /// <exception cref="V3ParameterOutOfToleranceException">Thrown when limit is negative, matching Nightscout V3 behavior.</exception>
    /// <exception cref="V3UnsupportedFilterOperatorException">Thrown when a filter names an unknown operator and <paramref name="isSearch"/> is set.</exception>
    /// <exception cref="V3SortConflictException">Thrown when both <c>sort</c> and <c>sort$desc</c> are given and <paramref name="isSearch"/> is set.</exception>
    /// <param name="isSearch">Whether the request's sort, limit and filters are read; a read of one document by identifier ignores them, as Nightscout does.</param>
    protected V3QueryParameters ParseV3QueryParameters(bool isSearch = true)
    {
        var query = HttpContext.Request.Query;

        var rawLimit = ParseIntParameter(query, "limit", MaxLimit);

        // Nightscout V3 API returns 400 for negative limit with "Parameter limit out of tolerance"
        if (isSearch && rawLimit < 0)
        {
            throw new V3ParameterOutOfToleranceException("limit");
        }

        var parameters = new V3QueryParameters
        {
            Limit = rawLimit,
            Offset = ParseIntParameter(query, "offset", 0),
            Fields = ParseStringArrayParameter(query, "fields"),
            Sort = isSearch ? ParseSort(query) : V3Sort.Default,
            Filter = ParseJsonParameter(query, "filter"),
            FilterCriteria = isSearch ? ParseV3FilterCriteria(query) : [],
        };

        // Handle skip as alias for offset
        var skip = ParseIntParameter(query, "skip", -1);
        if (skip >= 0)
        {
            parameters.Offset = skip;
        }

        // Validate limits to prevent abuse
        if (parameters.Limit < 1)
            parameters.Limit = 1;
        if (parameters.Limit > MaxLimit)
            parameters.Limit = MaxLimit;
        if (parameters.Offset < 0)
            parameters.Offset = 0;

        return parameters;
    }

    /// <summary>
    /// Parse Nightscout V3 filter criteria from query parameters
    /// Format: field$operator=value (e.g., category$eq=Fruit, carbs$gte=15)
    /// </summary>
    /// <param name="query">Query collection</param>
    /// <returns>List of parsed filter criteria</returns>
    private List<V3FilterCriteria> ParseV3FilterCriteria(IQueryCollection query)
    {
        var filterCriteria = new List<V3FilterCriteria>();
        var reservedParams = new HashSet<string>
        {
            "token",
            "sort",
            "sort$desc",
            "limit",
            "skip",
            "offset",
            "fields",
            "now",
            "filter",
            // Not Nightscout's: a search ignores them and sends the data. Read as filters, they match no document.
            "if-modified-since",
            "if-none-match",
        };
        var validOperators = new HashSet<string>
        {
            "eq",
            "ne",
            "gt",
            "gte",
            "lt",
            "lte",
            "in",
            "nin",
            "re",
        };
        var filterRegex = new System.Text.RegularExpressions.Regex(@"^(.+)\$([a-zA-Z]+)$");

        foreach (var (name, rawValue) in FilterParameters(query.Where(param => !reservedParams.Contains(param.Key.ToLower()))))
        {
            var field = name;
            var op = "eq";

            var match = filterRegex.Match(name);
            if (match.Success)
            {
                field = match.Groups[1].Value;
                op = match.Groups[2].Value;

                if (!validOperators.Contains(op))
                    throw new V3UnsupportedFilterOperatorException(op);
            }

            // Nightscout's search replaces any isValid filter with its own, which leaves out deleted documents.
            if (field == "isValid")
                continue;

            var value = ParseFilterValue(field, rawValue);

            filterCriteria.Add(
                new V3FilterCriteria
                {
                    Field = field,
                    Operator = op,
                    Value = value,
                }
            );
        }

        return filterCriteria;
    }

    /// <summary>
    /// The filters of a search by name, those of a <c>filter_parameters</c> among them: the Swagger page of
    /// Nightscout sends all its filters in that one parameter, separated by spaces.
    /// </summary>
    private static Dictionary<string, string?> FilterParameters(IEnumerable<KeyValuePair<string, StringValues>> query)
    {
        var filters = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, values) in query)
        {
            if (name != "filter_parameters")
            {
                filters[name] = values.FirstOrDefault();
                continue;
            }

            foreach (var filter in values.SelectMany(value => FilterStart.Split(value ?? "")).Where(f => f.Length > 0))
            {
                var parts = filter.Trim().Split('=', 2);
                filters[parts[0]] = parts.ElementAtOrDefault(1);
            }
        }

        return filters;
    }

    /// <summary>The space before a filter that names an operator; any other space is part of a value.</summary>
    private static readonly Regex FilterStart = new(@"\s+(?=[^\s=]*\$(?:eq|ne|gte|gt|lte|lt|in|nin|re)=)", RegexOptions.Compiled);

    private static readonly HashSet<string> DateFields = ["date", "srvModified", "srvCreated", "created_at"];

    /// <summary>The top-level fields of a document that hold text, by wire name: the ids, the names of the uploader and every string of the record.</summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout 15.0.9 (<c>lib/api3/shared/stringTools.js</c>) reads a value as a number or a
    /// boolean whatever field it is for, so there a food named <c>007</c> is found only by a value in quotes. Here the
    /// value of a text field is always text.
    /// </remarks>
    private static readonly HashSet<string> TextFields =
    [
        "_id", "identifier", "app", "device",
        .. DocumentOptions.GetTypeInfo(typeof(T)).Properties.Where(p => p.PropertyType == typeof(string)).Select(p => p.Name),
    ];

    /// <summary>
    /// Parse and convert filter value to appropriate type
    /// </summary>
    private object? ParseFilterValue(string field, string? rawValue)
    {
        if (string.IsNullOrEmpty(rawValue))
            return null;

        if (DateFields.Contains(field) && V3UploadTime.Read(rawValue.Trim('\'')) is { } time)
            return time.Mills;

        if (TextFields.Contains(field))
            return Unquoted(rawValue);

        // A whole number stays whole: a double this large serialises as 1E+17, which is no instant.
        if (long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wholeValue))
            return wholeValue;

        // Try to parse as number
        if (double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var numValue))
            return double.IsFinite(numValue)
                ? numValue
                : throw new V3InvalidRequestException("Invalid request parameters");

        // Parse boolean strings
        if (rawValue.Equals("true", StringComparison.OrdinalIgnoreCase))
            return true;
        if (rawValue.Equals("false", StringComparison.OrdinalIgnoreCase))
            return false;

        return Unquoted(rawValue);
    }

    /// <summary><paramref name="value"/> without the single quotes around it, if it has them.</summary>
    private static string Unquoted(string value) =>
        value.Length >= 2 && value.StartsWith('\'') && value.EndsWith('\'') ? value[1..^1] : value;

    /// <summary>
    /// Every operator on a field lands in one operator object, as Nightscout's storage layer builds
    /// it, so <c>date$gte=A&amp;date$lte=B</c> is a closed range.
    /// </summary>
    internal static string? ConvertFilterCriteriaToFindQuery(List<V3FilterCriteria>? filterCriteria)
    {
        if (filterCriteria == null || filterCriteria.Count == 0)
            return null;

        var operatorsByField = new Dictionary<string, Dictionary<string, object?>>();

        foreach (var criteria in filterCriteria)
        {
            var mongoOp = criteria.Operator switch
            {
                "eq" => "$eq",
                "ne" => "$ne",
                "gt" => "$gt",
                "gte" => "$gte",
                "lt" => "$lt",
                "lte" => "$lte",
                "in" => "$in",
                "nin" => "$nin",
                "re" => "$regex",
                _ => null,
            };
            if (mongoOp == null)
                continue;

            if (!operatorsByField.TryGetValue(criteria.Field, out var operators))
            {
                operators = new Dictionary<string, object?>();
                operatorsByField[criteria.Field] = operators;
            }

            operators[mongoOp] = mongoOp == "$eq" ? criteria.Value ?? "" : criteria.Value;
        }

        if (operatorsByField.Count == 0)
            return null;

        var conditions = operatorsByField.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Count == 1 && pair.Value.TryGetValue("$eq", out var equality)
                ? equality
                : pair.Value
        );

        return JsonSerializer.Serialize(conditions);
    }

    /// <summary>The filters of a search as a find query, or null when it names none.</summary>
    protected static string? FindOf(V3QueryParameters parameters) =>
        ConvertFilterCriteriaToFindQuery(parameters.FilterCriteria) ?? ConvertV3FilterToV1Find(parameters.Filter);

    /// <summary><paramref name="document"/> in the Nightscout wire shape.</summary>
    protected static JsonObject ToServedDocument<TDocument>(TDocument document) =>
        JsonSerializer.SerializeToNode(document, DocumentOptions)!.AsObject();

    /// <summary>
    /// Serializes <paramref name="document"/> as the Nightscout wire shape and stamps the v3
    /// <c>identifier</c>, also served as <c>_id</c>, as the 24-hex ObjectId a by-id read resolves.
    /// </summary>
    protected static JsonObject ToV3Document<TDocument>(TDocument document, string? id) =>
        WithIdentifier(ToServedDocument(document), id);

    /// <summary>
    /// <see cref="ToV3Document"/> as a search filters and orders it: with the zeros the wire form leaves out, which
    /// <c>fat$eq=0</c> would otherwise not find.
    /// </summary>
    protected static JsonObject ToFilterDocument<TDocument>(TDocument document, string? id) =>
        WithIdentifier(JsonSerializer.SerializeToNode(document, FilterOptions)!.AsObject(), id);

    /// <summary><paramref name="node"/> with <paramref name="id"/>, in its wire form, as its <c>_id</c> and <c>identifier</c>.</summary>
    protected static JsonObject WithIdentifier(JsonObject node, string? id)
    {
        if (MongoObjectId.Coerce(id) is { } identifier)
        {
            node["_id"] = identifier;
            node["identifier"] = identifier;
        }

        return node;
    }

    /// <summary>
    /// The documents with only the fields a <c>fields</c> parameter names, as Nightscout 15.0.9 cuts them
    /// (<c>lib/api3/shared/fieldsProjector.js</c>): <c>_all</c>, or no parameter, keeps every field, and a dotted
    /// name such as <c>pump.reservoir</c> keeps one field of an object or of each object in an array.
    /// </summary>
    protected IEnumerable<object> ApplyFieldSelection<TItem>(IEnumerable<TItem> data, string[]? fields)
    {
        if (fields is null or [] or ["_all"])
            return data.Cast<object>();

        return data.Select(item =>
        {
            var document = item is JsonObject node ? (JsonObject)node.DeepClone() : ToServedDocument<object>(item!);
            PruneToFields(document, fields);
            return (object)document;
        });
    }

    /// <summary>The names in the request's <c>fields</c> parameter, or null for all of them.</summary>
    protected string[]? RequestedFields() => ParseStringArrayParameter(Request.Query, "fields");

    private static void PruneToFields(JsonNode? value, IReadOnlyList<string> fields)
    {
        if (value is JsonArray array)
        {
            foreach (var item in array)
                PruneToFields(item, fields);
            return;
        }

        if (value is not JsonObject document)
            return;

        foreach (var (name, child) in document.ToList())
        {
            if (fields.Contains(name))
                continue;

            var prefix = name + ".";
            var below = fields.Where(field => field.StartsWith(prefix, StringComparison.Ordinal))
                .Select(field => field[prefix.Length..])
                .ToList();
            if (below.Count == 0 || child is not (JsonObject or JsonArray))
                document.Remove(name);
            else
                PruneToFields(child, below);
        }
    }

    /// <summary>
    /// Format a V3 ETag from a record timestamp. AAPS parses every V3 ETag by stripping the
    /// first three characters (<c>W/"</c>) and the trailing quote, then calling
    /// <c>toLong()</c> — so the value between the quotes MUST be a bare Unix-milliseconds
    /// number. Any other shape (e.g. a content hash) crashes the AAPS sync loop with
    /// <c>NumberFormatException</c> (#522).
    /// </summary>
    /// <param name="maxMills">Highest record timestamp in the response, in Unix milliseconds.</param>
    protected static string FormatCursorETag(long maxMills) => $"W/\"{maxMills}\"";

    /// <summary>
    /// Set V3 response headers including pagination, ETag, and caching
    /// </summary>
    /// <param name="data">Response data</param>
    /// <param name="parameters">Query parameters</param>
    /// <param name="lastModified">
    /// Newest record timestamp when the caller already knows it (e.g. computed from domain
    /// models before mapping to DTOs the timestamp reflection can't read).
    /// </param>
    protected void SetV3ResponseHeaders<TItem>(
        IReadOnlyCollection<TItem> data,
        V3QueryParameters parameters,
        DateTimeOffset? lastModified = null
    )
    {
        // Cursor-style ETag from the newest record; falls back to the current time for
        // collections whose items carry no recognizable timestamp.
        var effectiveLastModified =
            lastModified ?? GetLastModified(data.Cast<object>()) ?? DateTimeOffset.UtcNow;
        Response.Headers["ETag"] = FormatCursorETag(
            effectiveLastModified.ToUnixTimeMilliseconds()
        );

        Response.Headers["X-Limit"] = parameters.Limit.ToString();
        Response.Headers["X-Offset"] = parameters.Offset.ToString();

        // Set Link header for pagination
        var baseUrl = $"{Request.PublicScheme()}://{Request.Host}{Request.Path}";
        var links = new List<string>();

        if (parameters.Offset > 0)
        {
            var prevOffset = Math.Max(0, parameters.Offset - parameters.Limit);
            links.Add($"<{baseUrl}?limit={parameters.Limit}&offset={prevOffset}>; rel=\"prev\"");
        }

        // A search does not count the collection; a full page is the only sign of another.
        if (data.Count >= parameters.Limit)
        {
            var nextOffset = parameters.Offset + parameters.Limit;
            links.Add($"<{baseUrl}?limit={parameters.Limit}&offset={nextOffset}>; rel=\"next\"");
        }

        if (links.Count > 0)
        {
            Response.Headers["Link"] = string.Join(", ", links);
        }

        // Tenant reads must not be shared-cacheable: UseResponseCaching answers before
        // authentication runs, so a stored entry would outlive the credential check.
        Response.Headers["Cache-Control"] = "private, max-age=60";
        Response.Headers["Last-Modified"] = effectiveLastModified.UtcDateTime.ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The 304 a read of one document is answered when its <c>If-Modified-Since</c> names the second of
    /// <paramref name="srvModified"/> or a later one, else null, with the caching headers set
    /// (<see cref="NotModifiedExtensions.NotModifiedSinceWrite"/>). A missing or deleted document is answered first.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout 15.0.9 does this for every collection. Only food and settings do here: each
    /// document is one row, whose <c>srvModified</c> every write moves. An entry, treatment, device status or profile
    /// is put together from several rows, and can change while its <c>srvModified</c> stays or goes back (one half of a
    /// meal deleted, a duplicate copy added), so a 304 could keep a deleted dose with the client. Those reads send no
    /// <c>Last-Modified</c> and always send the document.
    /// </remarks>
    protected ActionResult? DocumentNotModified(long? srvModified)
    {
        var answer = this.NotModifiedSinceWrite(
            srvModified is { } mills ? DateTimeOffset.FromUnixTimeMilliseconds(mills) : null, HttpContext.Clock());
        if (answer is not null)
            VaryByFormat();
        return answer;
    }

    /// <summary>One address serves each output format (<see cref="V3Rendering"/>), and a 304 stands for one of them.</summary>
    private void VaryByFormat() => Response.Headers.Append("Vary", "Accept");

    /// <summary>
    /// Parse a legacy <c>created_at</c> string into Unix milliseconds.
    /// </summary>
    protected static long? ParseCreatedAtMills(string? createdAt)
    {
        if (string.IsNullOrEmpty(createdAt))
            return null;

        return DateTimeOffset.TryParse(
            createdAt,
            CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed
        )
            ? parsed.ToUnixTimeMilliseconds()
            : null;
    }

    /// <summary>
    /// Create a Nightscout V3-compatible error response: <c>{"status", "message"}</c>, plus
    /// <c>description</c> when one is given, as Nightscout's <c>sendJSONStatus</c> answers.
    /// </summary>
    /// <param name="statusCode">HTTP status code</param>
    /// <param name="message">Short title of the error</param>
    /// <param name="description">Why the request failed, in the caller's terms; omitted from the body when null or empty. Never an exception message.</param>
    /// <returns>Nightscout-compatible error response</returns>
    protected ActionResult CreateV3ErrorResponse(
        int statusCode,
        string message,
        string? description = null
    )
    {
        _logger.LogDebug("V3 error response: {StatusCode} - {Message}", statusCode, message);

        return StatusCode(
            statusCode,
            new V3ErrorResponse
            {
                Status = statusCode,
                Message = message,
                Description = string.IsNullOrEmpty(description) ? null : description,
            }
        );
    }

    /// <summary>
    /// Create a Nightscout V3-compatible success response
    /// Nightscout V3 API returns {"status": 200, "result": DATA} for success
    /// </summary>
    /// <param name="result">Result data</param>
    /// <returns>Nightscout-compatible success response</returns>
    /// <remarks>A request that asks for CSV or XML is answered with the bare documents in it (<see cref="V3Rendering"/>).</remarks>
    protected ActionResult CreateV3SuccessResponse(object result)
    {
        VaryByFormat();
        switch (V3Rendering.Negotiate(Request.Headers.Accept))
        {
            case null:
                return CreateV3ErrorResponse(StatusCodes.Status406NotAcceptable, "Unsupported output format requested");
            case V3Rendering.Csv:
                return Content(V3Rendering.ToCsv(ServedDocuments(result)), V3Rendering.Csv, Encoding.UTF8);
            case V3Rendering.Xml:
                var documents = ServedDocuments(result);
                return Content(
                    V3Rendering.ToXml(IsList(result) ? new JsonArray([.. documents]) : documents[0]), V3Rendering.Xml, Encoding.UTF8);
            default:
                return Ok(new V3Envelope<object> { Result = result });
        }
    }

    private static bool IsList(object result) => result is System.Collections.IEnumerable and not JsonObject;

    private static List<JsonObject> ServedDocuments(object result) =>
        IsList(result)
            ? [.. ((System.Collections.IEnumerable)result).Cast<object>().Select(ToServedDocument)]
            : [ToServedDocument(result)];

    /// <summary>
    /// Create the V3 success response for a delete: <c>{"status": 200}</c> with no result.
    /// AAPS treats any other success status on DELETE as unknown and stops syncing the collection.
    /// </summary>
    protected ActionResult CreateV3DeleteResponse()
    {
        return Ok(new { status = 200 });
    }

    /// <summary>
    /// The V3 answer to a read or update of a document that is not live: <c>410</c> with
    /// <c>{"status": 410}</c>, as Nightscout v15.0.9 answers a deleted document, when the id names a
    /// tombstone; otherwise the 404 a document never stored gets.
    /// </summary>
    /// <param name="tombstones">The tombstones the id names.</param>
    /// <param name="message">The 404's short title.</param>
    /// <param name="description">The 404's description.</param>
    protected async Task<ActionResult> V3MissingAsync(
        Task<IReadOnlyList<StoredTombstone>> tombstones, string message, string? description = null) =>
        (await tombstones).Count > 0
            ? V3Gone()
            : CreateV3ErrorResponse(404, message, description);

    /// <summary>
    /// The V3 answer to a read or update of a deleted document: <c>410</c> with <c>{"status": 410}</c>,
    /// as Nightscout v15.0.9 answers it.
    /// </summary>
    protected ActionResult V3Gone() =>
        StatusCode(StatusCodes.Status410Gone, new { status = StatusCodes.Status410Gone });

    /// <summary>
    /// A V3 DELETE, as Nightscout v15.0.9 answers it (<see cref="ITombstoneStore.DeleteAsync"/>):
    /// <c>{"status": 200}</c> for a live document and for one already deleted, which is deleted again;
    /// with <c>permanent=true</c> the document is erased. A document never stored, or already erased,
    /// is a 404.
    /// </summary>
    /// <param name="store">The tombstones of the collection's documents.</param>
    /// <param name="collection">The collection the document belongs to.</param>
    /// <param name="permanent">The <c>permanent</c> query value; only the exact string <c>true</c> erases.</param>
    /// <param name="deleteLive">Deletes the document's live rows; whether there were any.</param>
    /// <param name="tombstones">The tombstones the id names.</param>
    /// <param name="message">The 404's short title.</param>
    /// <param name="description">The 404's description.</param>
    /// <param name="ct">Cancels the delete.</param>
    protected async Task<ActionResult> V3DeleteAsync(
        ITombstoneStore store,
        V3Collection collection,
        string? permanent,
        Func<CancellationToken, Task<bool>> deleteLive,
        Func<CancellationToken, Task<IReadOnlyList<StoredTombstone>>> tombstones,
        string message,
        string description,
        CancellationToken ct) =>
        await store.DeleteAsync(collection, IsPermanent(permanent), deleteLive, tombstones, ct)
            ? CreateV3DeleteResponse()
            : CreateV3ErrorResponse(404, message, description);

    /// <summary>Whether a V3 DELETE's <c>permanent</c> query value erases: only the exact string <c>true</c>.</summary>
    protected static bool IsPermanent(string? permanent) => string.Equals(permanent, "true", StringComparison.Ordinal);

    /// <summary>
    /// The V3 answer to a create that stored a new document: 201 with the document's wire
    /// identifier and the server's write time as <c>lastModified</c>, <c>Location</c> pointing at
    /// <paramref name="getAction"/>, and <c>Last-Modified</c>.
    /// </summary>
    /// <param name="getAction">Name of the action that reads one document of the collection.</param>
    /// <param name="storedId">Stored id of the created document.</param>
    protected ActionResult V3Created(string getAction, string? storedId) =>
        V3Inserted(getAction, MongoObjectId.Coerce(storedId));

    /// <summary>
    /// Whether <paramref name="id"/> is one an erased document was served by or stored under
    /// (<see cref="ITombstoneStore.IsErasedAsync"/>). A write that names it stores nothing.
    /// </summary>
    protected async Task<bool> IsErasedAsync(V3Collection collection, string? id, CancellationToken ct) =>
        !string.IsNullOrEmpty(id)
        && HttpContext.RequestServices?.GetService<ITombstoneStore>() is { } store
        && await store.IsErasedAsync(collection, id, ct);

    /// <summary>
    /// The V3 answer to a write that stored a new document under <paramref name="identifier"/>,
    /// already in its wire form: 201 with the identifier and the server's write time as
    /// <c>lastModified</c>, <c>Location</c> pointing at <paramref name="getAction"/>, and
    /// <c>Last-Modified</c>.
    /// </summary>
    protected ActionResult V3Inserted(string getAction, string? identifier)
    {
        var lastModified = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Response.Headers["Last-Modified"] = FormatHttpDate(lastModified);
        // NightscoutJsonFilter replaces the result, and with it the Location CreatedAtAction would write.
        Response.Headers.Location = DocumentPath(identifier);
        return CreatedAtAction(
            getAction,
            new { id = identifier },
            new V3CreateResponse { Status = 201, Identifier = identifier, LastModified = lastModified }
        );
    }

    /// <summary>The path of the document a create or replace wrote: a PUT names it already, a POST its collection.</summary>
    private string DocumentPath(string? identifier) =>
        HttpMethods.IsPut(Request.Method)
            ? Request.Path.ToUriComponent()
            : $"{Request.Path.ToUriComponent().TrimEnd('/')}/{Uri.EscapeDataString(identifier ?? "")}";

    /// <summary>
    /// The V3 answer to a PUT that replaced a stored document: 200 with the server's write time as
    /// <c>lastModified</c>, and <c>Last-Modified</c>.
    /// </summary>
    protected ActionResult V3Replaced()
    {
        var lastModified = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Response.Headers["Last-Modified"] = FormatHttpDate(lastModified);
        return Ok(new { status = 200, lastModified });
    }

    /// <summary>
    /// The V3 answer to a PATCH that changed a stored document: <c>{"status": 200}</c> with no result,
    /// and <c>Last-Modified</c> as the server's write time.
    /// </summary>
    protected ActionResult V3Patched()
    {
        Response.Headers["Last-Modified"] = FormatHttpDate(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return Ok(new { status = 200 });
    }

    /// <summary>
    /// Validates common V3 fields as per Nightscout API behavior.
    /// Nightscout validates these fields before checking if the document exists.
    /// </summary>
    /// <param name="jsonData">The JSON data to validate</param>
    /// <returns>ActionResult with error if validation fails, null if validation passes</returns>
    protected ActionResult? ValidateV3CommonFields(JsonElement jsonData)
    {
        const long MinTimestamp = 946684800000; // Year 2000 in milliseconds

        // A document is an object; any other body has no fields to read, and upstream refuses it.
        if (jsonData.ValueKind != JsonValueKind.Object)
        {
            return CreateV3ErrorResponse(400, "Bad or missing request body");
        }

        // Check for 'date' field - Nightscout requires this for all V3 operations
        if (!jsonData.TryGetProperty("date", out var dateProperty))
        {
            return CreateV3ErrorResponse(400, "Bad or missing date field");
        }

        // Date must be a number greater than MIN_TIMESTAMP
        if (dateProperty.ValueKind != JsonValueKind.Number)
        {
            return CreateV3ErrorResponse(400, "Bad or missing date field");
        }

        if (!dateProperty.TryGetInt64(out var dateValue) || dateValue <= MinTimestamp)
        {
            return CreateV3ErrorResponse(400, "Bad or missing date field");
        }

        return null; // Validation passed
    }

    /// <summary>Nightscout's answer to a write that changes <paramref name="field"/>, which the client may not modify.</summary>
    protected ActionResult ImmutableFieldRefusal(string field) =>
        CreateV3ErrorResponse(400, $"Field {field} cannot be modified by the client");

    /// <summary>
    /// The body of a typed write as the client sent it, read again (<see cref="BufferRequestBodyAttribute"/>):
    /// the bound record cannot tell a field the body leaves out from one it sets to the default.
    /// </summary>
    protected Task<JsonElement> SentBodyAsync(CancellationToken cancellationToken) =>
        Request.ReadBufferedJsonAsync(cancellationToken);

    private static readonly string[] ReadOnlyFlags = ["isReadOnly", "readOnly", "readonly"];

    private static readonly string[] ImmutableFields =
    [
        "identifier", "date", "utcOffset", "eventType", "device", "app",
        "srvCreated", "subject", "srvModified", "modifiedBy", "isValid",
    ];

    /// <summary>
    /// Whether a sent <paramref name="field"/> goes unchecked against the <paramref name="stored"/> document,
    /// given whether that document <paramref name="holds"/> the field.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout 15.0.9 checks each of these.
    /// <list type="bullet">
    /// <item>Its create always stores <c>date</c> and <c>utcOffset</c>, so its update compares them with stored
    /// values. A settings document Nocturne wrote itself without them, and a food stored before it kept them, take a
    /// first one, as a document without <c>app</c> or <c>device</c> does.</item>
    /// <item>A profile that matched a create holds no <c>date</c> or <c>utcOffset</c> it can be compared on
    /// (<see cref="TakesFirstUploadTime"/>).</item>
    /// <item>An <c>eventType</c> sent for a stored Temp Basal is not refused: the update is answered as a
    /// success and not written (<see cref="LeavesTempBasal"/>).</item>
    /// </list>
    /// </remarks>
    private static bool IsUnchecked(V3Collection collection, string field, bool holds, JsonObject stored, bool deduplication) =>
        field switch
        {
            "date" or "utcOffset" => !holds
                && (collection == V3Collection.Settings || TakesFirstUploadTime(collection, deduplication)),
            "eventType" => collection == V3Collection.Treatments && StringOf(stored["eventType"]) == "Temp Basal",
            _ => false,
        };

    /// <summary>
    /// Whether the <c>date</c> and <c>utcOffset</c> of a create that matched a stored document go unread from its
    /// <c>created_at</c>, and a document that holds none takes a first one.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout stores a document's <c>date</c> and <c>utcOffset</c> when it is created, from
    /// the <c>created_at</c> its client sent. A profile is served the time its row was written as its
    /// <c>created_at</c>, so a date read from that matches no upload, and a client posting the same profile again
    /// without a <c>date</c> would be refused for it. A food stored with no date is served such a <c>created_at</c> too.
    /// </remarks>
    private static bool TakesFirstUploadTime(V3Collection collection, bool deduplication) =>
        collection == V3Collection.Food || (deduplication && collection == V3Collection.Profile);

    /// <summary>
    /// The sent immutable text fields as Nightscout 15.0.9 compares them, which purifies the body before it
    /// checks it (<c>lib/api3/shared/writePurifier.js</c>): through the sanitize rule the write applies. A settings
    /// write stores the text as sent.
    /// </summary>
    private void Purify(V3Collection collection, JsonObject sent)
    {
        if (collection == V3Collection.Settings)
            return;

        var text = new JsonObject();
        foreach (var field in ImmutableTextFields)
        {
            if (StringOf(sent[field]) is { } value)
                text[field] = value;
        }

        if (text.Count == 0 || ProbeOf(text) is not { } probe)
            return;

        var before = ToServedDocument(probe);
        _documentProcessingService.SanitizeNamed(probe, [.. text.Select(field => field.Key)]);
        var after = ToServedDocument(probe);
        foreach (var (field, _) in text)
        {
            if (StringOf(after[field]) is { } purified && purified != StringOf(before[field]))
                sent[field] = purified;
        }
    }

    private static T? ProbeOf(JsonObject text)
    {
        try
        {
            return text.Deserialize<T>(DocumentOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly string[] ImmutableTextFields = ["eventType", "device", "app", "subject", "modifiedBy"];

    /// <summary>
    /// The answer to an update that is not written: Nightscout 15.0.9's refusal of one to a read-only
    /// <paramref name="stored"/> document (422) or whose <paramref name="body"/> changes a field the client may not
    /// modify (<c>lib/api3/generic/update/validate.js</c>), a 412 for one whose client read an
    /// older version (<see cref="IsModifiedSinceClientRead"/>), or a success for one that <see cref="LeavesTempBasal"/>.
    /// Null when the update is to be written.
    /// </summary>
    /// <remarks>
    /// A value is unchanged when it equals the one <paramref name="stored"/> serves. A document that lacks
    /// <c>app</c> or <c>device</c>, as a v1 write leaves it, takes a first one, and one that lacks
    /// <c>isValid</c> takes <c>true</c>. An <c>identifier</c> equal to the <paramref name="id"/> the request
    /// resolved is unchanged too, since Nocturne resolves several ids to the one document. The body is
    /// purified first (<see cref="Purify"/>), and a <paramref name="replace"/> is read as Nightscout reads a
    /// PUT: <see cref="ParseDate"/>, and the <c>identifier</c> the route names in place of the body's, so a
    /// create that matched a stored document by its fields is not refused for another document's <c>identifier</c>.
    /// <see cref="IsUnchecked"/> names the fields it does not check, and an update that passes is still not
    /// written when it <see cref="LeavesTempBasal"/>.
    /// </remarks>
    /// <param name="collection">The collection the document is in.</param>
    /// <param name="body">The update as the client sent it.</param>
    /// <param name="stored">The stored document as a v3 read serves it.</param>
    /// <param name="id">The id the request named.</param>
    /// <param name="replace">True for a PUT, false for a PATCH.</param>
    /// <param name="deduplication">True for the update of a create that matched <paramref name="stored"/>, read as a PUT and answered as a <see cref="V3Deduplicated"/>.</param>
    protected ActionResult? UnwrittenUpdateAnswer(
        V3Collection collection, JsonElement body, JsonObject stored, string id, bool replace, bool deduplication = false)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return null;

        if (!deduplication && IsModifiedSinceClientRead(stored))
            return StatusCode(StatusCodes.Status412PreconditionFailed, new { status = StatusCodes.Status412PreconditionFailed });

        if (ReadOnlyFlags.Any(flag => stored[flag] is JsonValue { } value && value.TryGetValue(out bool set) && set))
            return CreateV3ErrorResponse(422, "Trying to modify read-only document");

        var sent = JsonObject.Create(body)!;
        Purify(collection, sent);
        if (replace)
        {
            ParseDate(sent);
            sent["identifier"] = id;
        }

        // NIGHTSCOUT-COMPAT: Nightscout compares the stored document as it is, with only a date equal to the
        // instant of a stored created_at accepted. The stored side is read as Nightscout's create would have
        // stored it, through ParseDate, so a client restating the date and utcOffset that create gives is accepted.
        var kept = (JsonObject)stored.DeepClone();
        if (!TakesFirstUploadTime(collection, deduplication))
            ParseDate(kept);

        foreach (var field in ImmutableFields)
        {
            if (sent.TryGetPropertyValue(field, out var value)
                && !IsSameAsStored(collection, field, value, kept, id, deduplication))
                return ImmutableFieldRefusal(field);
        }

        if (collection == V3Collection.Treatments && LeavesTempBasal(sent, kept))
        {
            return deduplication ? V3Deduplicated(id, (long?)NumberOf(stored["srvModified"]))
                : replace ? V3Replaced()
                : V3Patched();
        }

        return null;
    }

    /// <summary>
    /// Whether the request's <c>If-Unmodified-Since</c> names a second before the one <paramref name="stored"/> was
    /// last written in. A header that is no date is not a condition, as in Nightscout.
    /// </summary>
    /// <remarks>
    /// A document put together from several rows can change while its <c>srvModified</c> stays
    /// (<see cref="DocumentNotModified"/>), and such a change is not seen here.
    /// </remarks>
    private bool IsModifiedSinceClientRead(JsonObject stored) =>
        UploaderTimestamp.TryParse(Request.Headers.IfUnmodifiedSince.ToString(), out var since)
        && NumberOf(stored["srvModified"]) is { } modified
        && Math.Floor(modified / 1000) > since.ToUnixTimeSeconds();

    /// <summary>
    /// Nightscout 15.0.9's refusal of a body with no field in it, which a PUT and a PATCH give before they
    /// look for the document, or null.
    /// </summary>
    protected ActionResult? EmptyBodyRefusal(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && !body.EnumerateObject().Any()
            ? CreateV3ErrorResponse(400, "Bad or missing request body")
            : null;

    /// <summary>
    /// Nightscout 15.0.9's refusal of a PUT whose <c>date</c> and <c>created_at</c> both give no time, or null.
    /// The bound record would be stored at the server's time, which moves the document.
    /// </summary>
    protected ActionResult? UndatedReplaceRefusal(JsonElement body)
    {
        return Reads("date") || Reads("created_at") ? null : CreateV3ErrorResponse(400, "Bad or missing date field");

        bool Reads(string field) => body.TryGetProperty(field, out var value) && V3UploadTime.Read(value) is not null;
    }

    /// <summary>
    /// Whether an update <paramref name="sent"/> for a <paramref name="stored"/> Temp Basal names another
    /// <c>eventType</c>, and so is answered as a success and not written: every field stays as stored.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout refuses a changed <c>eventType</c> with 400. AAPS that holds a temp basal
    /// as a bolus, as an older Nocturne served one (see <see cref="Treatment.Insulin"/>), edits it under the
    /// temp basal's identifier, and a refusal could stall its upload queue. Writing it would re-type the temp
    /// basal, so the edit is dropped.
    /// </remarks>
    private static bool LeavesTempBasal(JsonObject sent, JsonObject stored) =>
        StringOf(stored["eventType"]) == "Temp Basal"
        && sent.TryGetPropertyValue("eventType", out var eventType)
        && StringOf(eventType) != "Temp Basal";

    private static bool IsSameAsStored(
        V3Collection collection, string field, JsonNode? value, JsonObject stored, string id, bool deduplication)
    {
        if (field == "identifier" && StringOf(value) == id)
            return true;

        stored.TryGetPropertyValue(field, out var storedValue);
        var holds = IsStored(collection, field, storedValue);
        if (IsUnchecked(collection, field, holds, stored, deduplication))
            return true;

        if (holds)
            return SameValue(value, storedValue!)
                || (field is "app" or "device" && StoredName(collection, value) is { } name && name == StringOf(storedValue));

        return field switch
        {
            "app" or "device" => true,
            "isValid" => value?.GetValueKind() == JsonValueKind.True,
            _ => false,
        };
    }

    /// <summary>
    /// A sent <c>app</c> or <c>device</c> as its column cuts it, so a client restating a longer name than the store
    /// keeps is not refused for a change it did not make.
    /// </summary>
    private static string? StoredName(V3Collection collection, JsonNode? sent) =>
        StringOf(sent) is not { } name ? null
        : collection == V3Collection.Settings ? ColumnText.Fit(name, ColumnLengths.Settings.Provenance)
        : ColumnText.DeviceOrApp(name);

    /// <summary>
    /// Whether the served document holds <paramref name="field"/>. A null is a field it leaves unset.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: an empty device status <c>device</c> is unset too. Nightscout compares it as
    /// stored, but Nocturne serves <c>""</c> for a status that was given none (<see cref="DeviceStatus.Device"/>),
    /// so its first device is taken as a v1 record's is.
    /// </remarks>
    private static bool IsStored(V3Collection collection, string field, JsonNode? value) =>
        value is not null
        && !(collection == V3Collection.DeviceStatus && field == "device" && StringOf(value) is "");

    private static bool SameValue(JsonNode? value, JsonNode stored) =>
        (value?.GetValueKind(), stored.GetValueKind()) switch
        {
            (JsonValueKind.Number, JsonValueKind.Number) => NumberOf(value) == NumberOf(stored),
            (JsonValueKind.String, JsonValueKind.String) => StringOf(value) == StringOf(stored),
            (JsonValueKind.True, JsonValueKind.True) or (JsonValueKind.False, JsonValueKind.False) => true,
            _ => false,
        };

    private static string? StringOf(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static double? NumberOf(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number
            ? double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)
            : null;

    /// <summary>
    /// Nightscout 15.0.9's <c>parseDate</c> (<c>lib/api3/generic/collection.js</c>), which its create and PUT run
    /// on the body: <c>date</c> becomes the time read from <c>date</c>, else from <c>created_at</c>, and
    /// <c>utcOffset</c>, when the document holds none, that time's offset. A number is read in the server's
    /// zone, which is UTC.
    /// </summary>
    private static void ParseDate(JsonObject document)
    {
        if ((ReadTime(document["date"]) ?? ReadTime(document["created_at"])) is not { } time)
            return;

        document["date"] = time.Mills;
        if (document["utcOffset"] is null)
            document["utcOffset"] = time.Offset;
    }

    private static (long Mills, int Offset)? ReadTime(JsonNode? node) =>
        node is JsonValue value ? V3UploadTime.Read(JsonSerializer.SerializeToElement(value)) : null;

    /// <summary>
    /// The V3 answer to a create that matched a document already stored: 200 with
    /// <c>isDeduplication</c>, the stored document's identifier, which a v3 read by id resolves, and
    /// its <c>lastModified</c>.
    /// </summary>
    /// <param name="storedId">Stored id of the existing document.</param>
    /// <param name="srvModified">The existing document's <c>srvModified</c>, in Unix milliseconds.</param>
    protected ActionResult V3Deduplicated(string? storedId, long? srvModified) =>
        V3DeduplicatedAs(MongoObjectId.Coerce(storedId), srvModified);

    /// <summary><see cref="V3Deduplicated"/> for an <paramref name="identifier"/> already in its wire form.</summary>
    protected ActionResult V3DeduplicatedAs(string? identifier, long? srvModified)
    {
        var lastModified = srvModified ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Response.Headers["Last-Modified"] = FormatHttpDate(lastModified);
        Response.Headers.Location = DocumentPath(identifier);
        return Ok(
            new V3CreateResponse
            {
                Status = 200,
                Identifier = identifier,
                IsDeduplication = true,
                LastModified = lastModified,
            }
        );
    }

    private static string FormatHttpDate(long mills) =>
        mills.ToUtcDateTime().ToString("R", CultureInfo.InvariantCulture);

    /// <summary>
    /// A V3 <c>history/{lastModified}</c> read: clamps <paramref name="limit"/>, reads one page,
    /// sets <c>Last-Modified</c> and <c>ETag</c> from the page's cursor, and answers with the
    /// V3 envelope around <paramref name="project"/>. AAPS advances its incremental-sync cursor
    /// from those headers; without them the cursor stays put and the same page is requested
    /// repeatedly. The response names no time a cache may keep it, so a client polling the cursor
    /// never reads a stored page.
    /// </summary>
    /// <param name="collection">Collection name for the request log.</param>
    /// <param name="lastModified">
    /// The request cursor, in Unix milliseconds. Null for a read that names it in the <c>Last-Modified</c> header
    /// (<see cref="HeaderCursor"/>), which also gets the changes made at that time.
    /// </param>
    /// <param name="limit">The requested page size, clamped to 1 through <see cref="MaxLimit"/>.</param>
    /// <param name="read">
    /// Reads the page that follows a cursor. Its <see cref="ModifiedSincePage{T}.CursorMills"/> is the
    /// collection's history clock, the same stamp the body's <c>srvModified</c> carries, which the
    /// next request pages on.
    /// </param>
    /// <param name="project">Shapes the page's records into the response result.</param>
    /// <param name="echoRequestCursorWhenEmpty">
    /// Whether a page with no cursor sends the request cursor back. AAPS's food and profile loaders
    /// throw on a missing <c>ETag</c>; the other collections send no cursor header when nothing
    /// changed, and AAPS keeps its cursor.
    /// </param>
    protected async Task<ActionResult> CreateV3HistoryResponseAsync<TRecord>(
        string collection,
        long? lastModified,
        int limit,
        Func<long, int, Task<ModifiedSincePage<TRecord>>> read,
        Func<IReadOnlyList<TRecord>, object> project,
        bool echoRequestCursorWhenEmpty = false
    )
    {
        if ((lastModified ?? HeaderCursor()) is not { } requested)
            return CreateV3ErrorResponse(400, "Bad or missing Last-Modified header/parameter");

        _logger.LogDebug(
            "V3 {Collection} history requested since {LastModified} with limit {Limit}",
            collection,
            requested,
            limit
        );

        // The read takes what follows a time.
        var page = await read(lastModified is null ? requested - 1 : requested, Math.Clamp(limit, 1, MaxLimit));

        var cursor = page.CursorMills ?? (echoRequestCursorWhenEmpty ? requested : null);
        if (cursor is { } cursorMills)
        {
            Response.Headers["Last-Modified"] = FormatHttpDate(cursorMills);
            Response.Headers["ETag"] = FormatCursorETag(cursorMills);
        }

        var documents = project(page.Records);
        return CreateV3SuccessResponse(
            RequestedFields() is { } fields && documents is System.Collections.IEnumerable items
                ? ApplyFieldSelection(items.Cast<object>(), fields).ToList()
                : documents);
    }

    /// <summary>
    /// The time of the request's <c>Last-Modified</c> header in Unix milliseconds, cut to the whole second as an HTTP
    /// date is, or null when the header is missing or gives none that a stored time can have.
    /// </summary>
    private long? HeaderCursor() =>
        V3UploadTime.Read(Request.Headers.LastModified.ToString()) is { } time
        && RepresentableInstant.Holds(time.Mills)
            ? time.Mills - time.Mills % 1000 : null;

    /// <summary>
    /// A V3 history read of a collection whose service returns the records alone: the cursor is the
    /// newest record's <paramref name="clock"/>, its history clock in Unix milliseconds, or none for an
    /// empty page. <paramref name="read"/> reads the records modified after a cursor, up to a limit, oldest
    /// clock first or last as the collection serves them.
    /// </summary>
    /// <inheritdoc cref="CreateV3HistoryResponseAsync{TRecord}"/>
    protected Task<ActionResult> CreateV3ClockHistoryResponseAsync<TRecord>(
        string collection,
        long? lastModified,
        int limit,
        Func<long, int, Task<IEnumerable<TRecord>>> read,
        Func<TRecord, long> clock,
        Func<IReadOnlyList<TRecord>, object> project
    ) =>
        CreateV3HistoryResponseAsync(
            collection,
            lastModified,
            limit,
            async (since, take) =>
            {
                var records = (await read(since, take)).ToList();
                return new ModifiedSincePage<TRecord>(
                    records,
                    records.Count > 0 ? records.Max(clock) : null
                );
            },
            project
        );

    /// <summary>
    /// Create a standardized V3 success response with metadata including pagination headers.
    /// Returns the Nightscout V3-compatible envelope: <c>{"status": 200, "result": [...]}</c>.
    /// </summary>
    /// <typeparam name="TItem">The type of items in the collection.</typeparam>
    /// <returns>The Nightscout V3 envelope around <paramref name="data"/>.</returns>
    protected IActionResult CreateV3CollectionResponse<TItem>(
        IReadOnlyCollection<TItem> data,
        V3QueryParameters parameters,
        DateTimeOffset? lastModified = null
    )
    {
        var responseData =
            parameters.Fields != null
                ? ApplyFieldSelection(data, parameters.Fields)
                : data.Cast<object>();

        SetV3ResponseHeaders(data, parameters, lastModified);

        return CreateV3SuccessResponse(responseData.ToList());
    }

    #region Parameter Parsing Helpers

    private int ParseIntParameter(IQueryCollection query, string key, int defaultValue)
    {
        if (
            query.TryGetValue(key, out var values)
            && int.TryParse(values.FirstOrDefault(), out var result)
        )
        {
            return result;
        }
        return defaultValue;
    }

    private V3Sort ParseSort(IQueryCollection query)
    {
        var ascending = ParseStringParameter(query, "sort");
        var descending = ParseStringParameter(query, "sort$desc");

        return (ascending, descending) switch
        {
            ({ Length: > 0 }, { Length: > 0 }) => throw new V3SortConflictException(),
            (_, { Length: > 0 }) => new V3Sort(descending, true),
            ({ Length: > 0 }, _) => new V3Sort(ascending, false),
            _ => V3Sort.Default,
        };
    }

    /// <summary>The read-side sort field a request names; any field a store cannot order by is time.</summary>
    protected static ReadSortField ReadSortFieldOf(V3Sort sort) => sort.Field switch
    {
        "srvModified" => ReadSortField.SrvModified,
        "sgv" => ReadSortField.Sgv,
        _ => ReadSortField.Time,
    };

    private string? ParseStringParameter(IQueryCollection query, string key)
    {
        if (query.TryGetValue(key, out var values))
        {
            return values.FirstOrDefault();
        }
        return null;
    }

    private string[]? ParseStringArrayParameter(IQueryCollection query, string key)
    {
        if (query.TryGetValue(key, out var values))
        {
            var value = values.FirstOrDefault();
            if (!string.IsNullOrEmpty(value))
            {
                return value
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .ToArray();
            }
        }
        return null;
    }

    private JsonElement? ParseJsonParameter(IQueryCollection query, string key)
    {
        if (query.TryGetValue(key, out var values))
        {
            var value = values.FirstOrDefault();
            if (!string.IsNullOrEmpty(value))
            {
                try
                {
                    return JsonSerializer.Deserialize<JsonElement>(value);
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to parse JSON parameter {Key}: {Value}",
                        key,
                        LogText.Sanitize(value)
                    );
                }
            }
        }
        return null;
    }

    #endregion

    #region Protected Helper Methods

    /// <summary>
    /// The V3 JSON filter as a find query. The find parser reads the JSON form directly, so the
    /// operator and value structure passes through untouched.
    /// </summary>
    /// <param name="filter">V3 filter object</param>
    /// <returns>The filter's JSON text, or null when there is no filter</returns>
    protected static string? ConvertV3FilterToV1Find(JsonElement? filter) => filter?.GetRawText();

    /// <summary>
    /// Extract type filter from V3 filter
    /// </summary>
    /// <param name="filter">V3 filter object</param>
    /// <returns>Type value or null</returns>
    protected string? ExtractTypeFromFilter(JsonElement? filter)
    {
        if (
            filter is { ValueKind: JsonValueKind.Object } value
            && value.TryGetProperty("type", out var typeProperty)
            && typeProperty.ValueKind == JsonValueKind.String
        )
        {
            return typeProperty.GetString();
        }

        return null;
    }

    /// <summary>
    /// Get last modified timestamp from collection
    /// </summary>
    /// <param name="items">Collection of items</param>
    /// <returns>Last modified timestamp or null</returns>
    protected DateTimeOffset? GetLastModified(IEnumerable<object> items)
    {
        if (!items.Any())
            return null;

        try
        {
            DateTimeOffset? lastModified = null;

            foreach (var item in items)
            {
                DateTimeOffset? itemModified = null;

                // Try to get timestamp from various possible properties
                var itemType = item.GetType();

                // Check for Mills property
                var millsProperty = itemType.GetProperty("Mills");
                if (millsProperty != null && millsProperty.GetValue(item) is long mills)
                {
                    itemModified = DateTimeOffset.FromUnixTimeMilliseconds(mills);
                }

                // Check for SrvModified property (DateTimeOffset or Unix milliseconds)
                var srvModified = itemType.GetProperty("SrvModified")?.GetValue(item) switch
                {
                    DateTimeOffset dto => dto,
                    long srvMills => DateTimeOffset.FromUnixTimeMilliseconds(srvMills),
                    _ => (DateTimeOffset?)null,
                };
                if (srvModified != null)
                {
                    itemModified = srvModified;
                }

                // Check for CreatedAt property (DateTimeOffset or ISO-8601 string)
                var createdAtProperty = itemType.GetProperty("CreatedAt");
                var createdAt = createdAtProperty?.GetValue(item) switch
                {
                    DateTimeOffset dto => dto,
                    string s when ParseCreatedAtMills(s) is long createdAtMills =>
                        DateTimeOffset.FromUnixTimeMilliseconds(createdAtMills),
                    _ => (DateTimeOffset?)null,
                };
                if (createdAt != null && (itemModified == null || createdAt > itemModified))
                {
                    itemModified = createdAt;
                }

                if (itemModified != null && (lastModified == null || itemModified > lastModified))
                {
                    lastModified = itemModified;
                }
            }

            return lastModified;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get last modified timestamp");
            return null;
        }
    }

    /// <summary>
    /// Create V3 collection response
    /// </summary>
    /// <typeparam name="TData">Type of the data</typeparam>
    /// <param name="data">Response data</param>
    /// <param name="totalCount">Total count for pagination</param>
    /// <param name="lastModified">Last modified timestamp</param>
    /// <returns>V3 collection response</returns>
    protected ActionResult<V3CollectionResponse<object>> CreateV3Response<TData>(
        IEnumerable<TData> data,
        long? totalCount = null,
        DateTimeOffset? lastModified = null
    )
    {
        var response = new V3CollectionResponse<object>
        {
            Data = data.Cast<object>().ToList(),
            Meta = new V3ResponseMetadata
            {
                TotalCount = (int)(totalCount ?? 0),
                Timestamp = lastModified ?? DateTimeOffset.UtcNow,
            },
        };

        return Ok(response);
    }

    #endregion
}
