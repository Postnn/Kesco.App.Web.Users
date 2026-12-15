using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.Inventory;

namespace Kesco.App.Web.Users.Services;

/// <summary>Совместимая HTTP-точка входа для старого дерева организаций.</summary>
public static class UserDataEndpoint
{
    private const string StateParameter = "UsersTreeState";
    private const int MaxStateLength = 32_768;

    /// <summary>Регистрирует загрузку дерева и сохранение личного состояния.</summary>
    public static void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapMethods("/UserData.ashx", ["GET", "POST"], HandleAsync).RequireAuthorization();

    private static async Task<IResult> HandleAsync(HttpContext context, DbManager db, CancellationToken ct)
    {
        var request = context.Request;
        var query = request.Query;
        context.Response.Headers.CacheControl = "no-store";
        if (!TryReadId(query["clid"].ToString(), out var clid))
            return Results.BadRequest();

        if (query["type"] == "save_state")
            return await SaveStateAsync(request, db, clid, ct);
        if (!HttpMethods.IsGet(request.Method) || query["searchParam"] == "filter")
            return Results.BadRequest();

        if (!TryReadId(query["nodeid"] == "#" ? "" : query["nodeid"].ToString(), out var nodeId) ||
            !TryReadId(query["loadId"].ToString(), out var loadId) ||
            !TryReadIds(FirstValue(query, "rootids", "root", "parent"), out var requestedRoots) ||
            !TryReadIds(query["selectedids"].ToString(), out var selectedIds))
            return Results.BadRequest();

        var tree = new OrganisationTree(await EmployeeSearchData.ReadOrganisationsAsync(db, ct));
        if (nodeId > 0)
        {
            var branch = tree.ReadBranch(nodeId);
            return branch is null ? Results.NotFound() : Json(branch);
        }

        if (loadId > 0)
            return Json(tree.Restore([loadId], [], query["return"] != "2"));
        if (selectedIds.Length > 0)
            return Json(tree.Restore(selectedIds, [], query["return"] != "2"));
        if (requestedRoots.Length > 0)
            return Json(tree.ReadPartial(requestedRoots));
        if (bool.TryParse(query["stateLoad"], out var restore) && restore)
        {
            var raw = await EmployeeSearchData.ReadOrganisationStateAsync(db, clid, ct);
            if (TryReadState(raw, out var saved))
                return Json(tree.Restore(saved.Selected, saved.Open, query["return"] != "2"));
        }

        return Json(tree.Restore([], [], false));
    }

    private static async Task<IResult> SaveStateAsync(HttpRequest request, DbManager db, int clid, CancellationToken ct)
    {
        if (!HttpMethods.IsPost(request.Method) || !request.HasFormContentType ||
            request.Query["ParamName"] != StateParameter || request.ContentLength is null or > MaxStateLength)
            return Results.BadRequest();
        if (!SameOrigin(request))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var form = await request.ReadFormAsync(ct);
        var raw = form["state"].ToString();
        if (!TryReadState(raw, out var state))
            return Results.BadRequest();

        var canonical = SerializeState(state.Open.Select(Key), state.Selected.Select(Key));
        await EmployeeSearchData.SaveOrganisationStateAsync(db, clid, canonical, ct);
        return Results.Ok();
    }

    private static bool SameOrigin(HttpRequest request)
    {
        var source = request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(source))
            source = request.Headers.Referer.ToString();
        return Uri.TryCreate(source, UriKind.Absolute, out var origin)
            && string.Equals(origin.GetLeftPart(UriPartial.Authority),
                $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
    }

    private static IResult Json(object value) =>
        Results.Content(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "text/json; charset=utf-8");

    private static bool TryReadId(string value, out int id)
    {
        id = 0;
        return string.IsNullOrWhiteSpace(value)
            || int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id >= 0;
    }

    private static bool TryReadIds(string value, out int[] ids)
    {
        ids = [];
        if (value.Length > MaxStateLength)
            return false;
        var found = new HashSet<int>();
        foreach (var item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryReadId(item, out var id))
                return false;
            if (id > 0)
                found.Add(id);
        }
        ids = found.ToArray();
        return true;
    }

    private static string FirstValue(IQueryCollection query, params string[] keys) =>
        keys.Select(key => query[key].ToString()).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";

    internal static string SerializeState(IEnumerable<string> open, IEnumerable<string> selected) =>
        JsonSerializer.Serialize(new { core = new { open, selected } });

    internal static bool TryReadState(string? raw, out LegacyState state)
    {
        state = new([], []);
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxStateLength)
            return false;
        try
        {
            using var json = JsonDocument.Parse(raw);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (root.TryGetProperty("core", out var core))
                root = core;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryReadStateKeys(root, "open", out var expanded) ||
                !TryReadStateKeys(root, "selected", out var selected))
                return false;
            state = new(expanded, selected);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadStateKeys(JsonElement root, string property, out int[] keys)
    {
        keys = [];
        if (!root.TryGetProperty(property, out var field))
            return true;
        if (field.ValueKind != JsonValueKind.Array)
            return false;
        var found = new HashSet<int>();
        foreach (var element in field.EnumerateArray())
        {
            if (element.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
                !TryReadId(element.ToString(), out var id))
                return false;
            if (id > 0)
                found.Add(id);
        }
        keys = found.ToArray();
        return true;
    }

    private static string Key(int id) => id.ToString(CultureInfo.InvariantCulture);

    internal sealed record LegacyState(int[] Open, int[] Selected);
    private sealed record Node(string Id, string Text, string? Status, NodeState State, IReadOnlyList<Node> Children,
        string Type, [property: JsonPropertyName("li_attr")] NodeAttributes Attributes);
    private sealed record NodeState(bool Opened, bool Selected, bool Loaded);
    private sealed record NodeAttributes(string Text, string ParentId, string Status);

    private sealed class OrganisationTree(IEnumerable<EmployeeOrganisationRow> rows)
    {
        private readonly Dictionary<int, EmployeeOrganisationRow> _nodes = rows.ToDictionary(row => row.Id);
        private readonly ILookup<int, EmployeeOrganisationRow> _children = rows.ToLookup(row => row.Parent ?? 0);

        public Node? ReadBranch(int id) => _nodes.GetValueOrDefault(id) is { } row
            ? Read(row, [id], [], [])
            : null;

        public IReadOnlyList<Node> ReadPartial(int[] ids)
        {
            HashSet<int> roots = [.. ids];
            return _nodes.Values.Where(row => roots.Contains(row.Id))
                .Select(row => Read(row, [row.Id], [], [])).ToArray();
        }

        public Node Restore(int[] selected, int[] expanded, bool showSelection)
        {
            HashSet<int> opened = [.. expanded];
            foreach (var id in selected.Concat(expanded))
            {
                var current = id;
                var visited = new HashSet<int>();
                while (current > 0 && visited.Add(current) && _nodes.GetValueOrDefault(current) is { } row)
                {
                    opened.Add(current);
                    current = row.Parent ?? 0;
                }
            }

            HashSet<int> selectedIds = showSelection ? [.. selected] : [];
            var organisations = _children[0].Select(row => Read(row, opened, selectedIds, [])).ToArray();
            return new("0", "Организации", null, new(true, false, true), organisations, "folder",
                new("Организации", "#", "0"));
        }

        private Node Read(EmployeeOrganisationRow row, HashSet<int> expanded, HashSet<int> selected, HashSet<int> path)
        {
            var hasChildren = _children.Contains(row.Id);
            var isOpen = expanded.Contains(row.Id) && path.Count < 64 && path.Add(row.Id);
            var kids = isOpen
                ? _children[row.Id].Where(child => !path.Contains(child.Id)).Select(child => Read(child, expanded, selected, path)).ToArray()
                : [];
            if (isOpen)
                path.Remove(row.Id);

            return new(Key(row.Id), HtmlEncoder.Default.Encode(row.Name), null,
                new(isOpen, selected.Contains(row.Id), isOpen || !hasChildren), kids,
                hasChildren ? "folder" : "file", new(row.Name, Key(row.Parent ?? 0), "0"));
        }
    }
}
