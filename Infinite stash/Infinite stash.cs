using System.Reflection;
using System.Text.Json;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Servers;
using Path = System.IO.Path;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using Range = SemanticVersioning.Range;

namespace InfiniteStashServer
{
    public record ModMetadata : IModMetadata
    {
        public string ModGuid { get; init; } = "com.vinarator.infinitestash";
        public string Name { get; init; } = "InfiniteStash";
        public string Author { get; init; } = "Vinarator";
        public SemanticVersioning.Version Version { get; init; } = new("1.1.0");
        public Range SptVersion { get; init; } = new("~5.0.1");
        public string License { get; init; } = "MIT";
        public bool HasPrepatcher { get; init; } = false;
        public Dictionary<string, Range>? ModDependencies { get; init; } = null;
        public string? Url { get; init; } = "https://sp-mod.com/mod/2782/infinite-stash";
        public List<string>? Contributors { get; init; } = null;
        public List<string>? Incompatibilities { get; init; } = null;
    }

    public sealed class ResizeRequest : IRequestData
    {
        public string Stash { get; set; } = "";
        public int Rows { get; set; }
        public Dictionary<string, int[]> Items { get; set; } = new();
    }

    [Injectable]
    public sealed class ResizeRouter(JsonUtil json, Mod mod) : StaticRouter(json,
    [
        new RouteAction<ResizeRequest>("/infinitestash/resize", (_, data, session, _, token) =>
            ValueTask.FromResult(mod.Apply(token, session, data)))
    ]);

    public sealed class StashHeightPatch : AbstractPatch
    {
        internal static IReadOnlyDictionary<MongoId, int> Heights = new Dictionary<MongoId, int>();

        protected override MethodBase GetTargetMethod() => typeof(InventoryHelper).GetMethod(
            "GetPlayerStashSize", BindingFlags.NonPublic | BindingFlags.Instance, [typeof(PmcData)])
            ?? throw new MissingMethodException("InventoryHelper.GetPlayerStashSize");

        [PatchPostfix]
        public static void Postfix(PmcData __0, ref (int Width, int Height) __result)
        {
            var extra = __0.Bonuses?.FirstOrDefault(b => b.Type == BonusType.StashRows)?.Value;
            if (extra is not > 0 || __0.Inventory?.Stash is not { } stash) return;
            var item = __0.Inventory.Items?.FirstOrDefault(i => i.Id == stash);
            if (item != null && Heights.TryGetValue(item.Template, out int total) && __result.Height == total + (int)extra)
                __result.Height = total;
        }
    }

    [Injectable(TypePriority = OnLoadOrder.PostLoad)]
    public sealed class Mod(TemplateTable templates, SaveServer saves, InventoryHelper inventory) : IOnLoad
    {
        private const int LegacyMaxRows = 100000;
        private static readonly StashHeightPatch HeightPatch = new();

        internal static int ReadRows(string file)
        {
            if (!File.Exists(file)) return 10000;
            bool section = false;
            foreach (string raw in File.ReadLines(file))
            {
                string line = raw.Trim();
                if (line.StartsWith('[')) section = line == "[Stash]";
                if (!section) continue;
                var entry = line.Split('=', 2, StringSplitOptions.TrimEntries);
                if (entry.Length == 2 && entry[0] == "Rows" && int.TryParse(entry[1], out int rows))
                    return Math.Clamp(rows, 1, 10000);
            }
            return 10000;
        }

        internal static bool Fit(List<(ItemLocation Pos, int W, int H)> items, int width, int rows,
            List<(ItemLocation Pos, int X, int Y)> moves)
        {
            if (items.All(i => i.Pos.Y + i.H <= rows)) return true;
            if (items.Sum(i => (long)i.W * i.H) > width * rows) return false;
            int start = moves.Count;
            bool fits = true;
            var ceiling = Enumerable.Repeat(rows, width).ToArray();
            foreach (var (pos, w, h) in items.OrderByDescending(i => i.Pos.Y))
            {
                int x = pos.X!.Value, y = pos.Y!.Value;
                for (int col = x; col < x + w; col++) y = Math.Min(y, ceiling[col] - h);
                if (y < 0) { fits = false; break; }
                Array.Fill(ceiling, y, x, w);
                if (y != pos.Y) moves.Add((pos, x, y));
            }
            if (fits) return true;

            moves.RemoveRange(start, moves.Count - start);
            var used = new ulong[rows];
            foreach (var (pos, w, h) in items.OrderBy(i => i.Pos.Y + i.H > rows).ThenByDescending(i => i.Pos.Y))
            {
                int x = pos.X!.Value, y = pos.Y!.Value;
                ulong mask = (1UL << w) - 1;
                if (y + h > rows)
                {
                    var columns = Enumerable.Range(0, width - w + 1).OrderBy(c => Math.Abs(c - x)).ToArray();
                    for (y = rows - h; y >= 0; y--)
                    {
                        ulong busy = 0;
                        for (int j = 0; j < h; j++) busy |= used[y + j];
                        x = -1;
                        foreach (int c in columns)
                            if ((busy & (mask << c)) == 0) { x = c; break; }
                        if (x >= 0) break;
                    }
                    if (y < 0) return false;
                    moves.Add((pos, x, y));
                }
                for (int j = 0; j < h; j++) used[y + j] |= mask << x;
            }
            return true;
        }

        private static readonly Dictionary<MongoId, int> Original = new();

        public Task OnLoadAsync(CancellationToken cancellationToken)
        {
            if (!HeightPatch.IsActive) HeightPatch.Enable();
            Apply(cancellationToken, default, null);
            return Task.CompletedTask;
        }

        internal string Apply(CancellationToken cancellationToken, MongoId session, ResizeRequest? request)
        {
            lock (Original) return Resize(cancellationToken, session, request);
        }

        private string Resize(CancellationToken cancellationToken, MongoId session, ResizeRequest? request)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cfg = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "BepInEx",
                "config", "com.vinarator.infinitestash.cfg"));
            var state = cfg + ".rows";
            int previous = 10000;
            int requested = previous;
            var grids = templates.Items.Values.Where(t => t.Parent == "566abbb64bdc2d144c8b457d")
                .ToDictionary(t => t.Id, t => t.Properties?.Grids?.FirstOrDefault(g => g.Name == "hideout")?.Properties);
            foreach (var (id, grid) in grids)
                if (grid?.CellsV is int height) Original.TryAdd(id, height);
            var active = new Dictionary<string, ItemLocation>();
            var staged = new List<(ItemLocation Saved, ItemLocation Proposed)>();
            int appliedHeight = 0;
            static string Reject(string error)
            {
                Console.WriteLine($"[InfiniteStash] Resize rejected: {error}");
                return JsonSerializer.Serialize(new { error });
            }
            var moves = new List<(ItemLocation Pos, int X, int Y)>();
            try
            {
                if (File.Exists(state) && int.TryParse(File.ReadAllText(state), out int savedRows))
                    previous = Math.Clamp(savedRows, 1, LegacyMaxRows);
                requested = ReadRows(cfg);
                var profiles = saves.GetProfiles();
                if (request != null && (request.Rows != requested || !profiles.ContainsKey(session)))
                    return Reject("The active profile or row setting changed. Reopen the stash.");
                foreach (var (profileId, profile) in profiles)
                {
                    var bag = profile.CharacterData?.PmcData?.Inventory;
                    if (bag?.Stash is not { } stash || bag.Items is not { } items) continue;
                    var template = items.First(i => i.Id == stash).Template;
                    var grid = grids[template];
                    if (grid?.CellsH is not int width || width is < 1 or > 63 || !Original.TryGetValue(template, out int original))
                        throw new InvalidDataException("Unknown stash dimensions");
                    int target = Math.Max(original + 1, requested);
                    bool current = request != null && profileId == session;
                    if (current)
                    {
                        if (request!.Stash != stash.ToString()) return Reject("Open your main character stash.");
                        appliedHeight = target;
                    }
                    var occupied = new Dictionary<int, ulong>();
                    var hash = items.GetInventoryItemHash();
                    var boxes = new List<(ItemLocation, int, int)>();
                    string parent = stash.ToString();
                    foreach (var item in items.Where(i => i.ParentId == parent))
                    {
                        var size = inventory.GetItemSizeFromHash(item.Template, item.Id, hash);
                        if (item.Location?.Value is not ItemLocation pos || pos.X is not int x || pos.Y is not int y)
                            throw new InvalidDataException("Unknown item location");
                        if (current)
                        {
                            string key = item.Id.ToString();
                            if (!request!.Items.TryGetValue(key, out var cell) || cell is not [_, _, _])
                                return Reject("The item list changed. Finish moving items and reopen the stash.");
                            if (cell[2] != (int)pos.R)
                                return Reject("An item rotation is still pending. Finish the move and try again.");
                            x = cell[0];
                            y = cell[1];
                            var proposed = pos with { X = x, Y = y };
                            staged.Add((pos, proposed));
                            pos = proposed;
                            active[key] = proposed;
                        }
                        var (w, h) = pos.R == ItemRotation.Vertical ? (size.Height, size.Width) : (size.Width, size.Height);
                        if (w < 1 || h < 1 || x < 0 || y < 0 || x > width - w)
                            throw new InvalidDataException("Invalid item dimensions");
                        if (current)
                        {
                            if (y > Math.Max(original + 1, previous) - h)
                                return Reject("An item is outside the current stash. Reopen the stash.");
                            ulong mask = ((1UL << w) - 1) << x;
                            for (int row = y; row < y + h; row++)
                            {
                                ulong used = occupied.GetValueOrDefault(row);
                                if ((used & mask) != 0) return Reject("Items overlap. Finish moving items and try again.");
                                occupied[row] = used | mask;
                            }
                        }
                        boxes.Add((pos, w, h));
                    }
                    if (!Fit(boxes, width, target, moves))
                        throw new InvalidOperationException("No space for all items");
                }
                if (request != null && (appliedHeight == 0 || active.Count != request.Items.Count))
                    return Reject("The item list changed. Finish moving items and reopen the stash.");
                if (requested != previous)
                {
                    File.WriteAllText(state + ".tmp", requested.ToString());
                    File.Move(state + ".tmp", state, true);
                }
            }
            catch (Exception ex)
            {
                moves.Clear();
                staged.Clear();
                requested = previous;
                Console.WriteLine($"[InfiniteStash] Keeping previous size: {ex.Message}");
                if (request != null) return JsonSerializer.Serialize(new { rows = previous, height = 0 });
                if (File.Exists(cfg) && ex is InvalidOperationException or InvalidDataException or KeyNotFoundException)
                {
                    try
                    {
                        var lines = File.ReadAllLines(cfg);
                        int index = Array.FindIndex(lines, l => l.StartsWith("Rows = ", StringComparison.Ordinal));
                        if (index >= 0)
                        {
                            lines[index] = $"Rows = {previous}";
                            File.WriteAllLines(cfg + ".tmp", lines);
                            File.Move(cfg + ".tmp", cfg, true);
                        }
                    }
                    catch (Exception error) { Console.WriteLine(error.Message); }
                }
            }
            foreach (var (pos, x, y) in moves) (pos.X, pos.Y) = (x, y);
            foreach (var (saved, proposed) in staged)
                (saved.X, saved.Y) = (proposed.X, proposed.Y);
            foreach (var (id, grid) in grids)
                if (grid != null && Original.TryGetValue(id, out int original)) grid.CellsV = Math.Max(original + 1, requested);
            StashHeightPatch.Heights = grids.Where(p => p.Value?.CellsV is > 0)
                .ToDictionary(p => p.Key, p => p.Value!.CellsV!.Value);
            Console.WriteLine($"[InfiniteStash] Requested rows: {requested}, moved items: {moves.Count}.");
            return request == null ? "{}" : JsonSerializer.Serialize(new
            {
                rows = requested,
                height = appliedHeight,
                items = active.ToDictionary(k => k.Key, k => new[] { k.Value.X, k.Value.Y })
            });
        }
    }
}
