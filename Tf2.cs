using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace QcModelMaker;

internal record PlayerClass(string Name, string Key, string File, params string[] ItemSuffixes)
{
    public override string ToString() => Name;
}

internal sealed record CosmeticStyle(int Number, string? Name, string Model, int? Red, int? Blue, Dictionary<string, int> Bodygroups)
{
    public override string ToString() => string.IsNullOrEmpty(Name) ? $"Style {Number + 1}" : $"Style {Number + 1} – {Name}";
}

internal record Cosmetic(int Id, string Name, string Model, int? Red, int? Blue, Dictionary<string, int> Bodygroups)
{
    public IReadOnlyList<CosmeticStyle> Styles { get; init; } = [];

    public Cosmetic WithStyle(int number) => Styles.FirstOrDefault(style => style.Number == number) is { } style
        ? this with { Name = $"{Name} ({style})", Model = style.Model, Red = style.Red, Blue = style.Blue, Bodygroups = style.Bodygroups }
        : this;

    public override string ToString() => Name;
}

internal sealed class Tf2
{
    public static readonly PlayerClass[] Classes =
    [
        new("Scout", "scout", "scout", "scout"),
        new("Soldier", "soldier", "soldier", "soldier"),
        new("Pyro", "pyro", "pyro", "pyro"),
        new("Demoman", "demoman", "demo", "demo", "demoman"),
        new("Heavy", "heavy", "heavy", "heavy", "heavyweapons"),
        new("Engineer", "engineer", "engineer", "engineer", "engi", "eng"),
        new("Medic", "medic", "medic", "medic"),
        new("Sniper", "sniper", "sniper", "sniper"),
        new("Spy", "spy", "spy", "spy")
    ];

    private readonly Vpk misc;
    private readonly Lazy<Vpk[]> materialArchives;
    private readonly Dictionary<string, string[]> materials;
    public string Root { get; }
    public string Game => Path.Combine(Root, "tf");
    public string Compiler => Path.Combine(Root, "bin", "studiomdl.exe");
    public Dictionary<string, List<Cosmetic>> Catalog { get; }

    public static string? Discover()
    {
        string? steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")?.GetValue("SteamPath") as string;
        if (string.IsNullOrWhiteSpace(steam)) return null;
        List<string> libraries = [steam];
        string libraryFile = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(libraryFile))
        {
            var library = KeyValues.Parse(File.ReadAllText(libraryFile))["libraryfolders"];
            if (library != null)
                libraries.AddRange(library.Children.Select(pair => pair.Value.Get("path") ?? pair.Value.Value)
                    .OfType<string>().Where(Directory.Exists));
        }
        return libraries.Select(path => Path.Combine(path, "steamapps", "common", "Team Fortress 2"))
            .FirstOrDefault(path => File.Exists(Path.Combine(path, "tf", "tf2_misc_dir.vpk")));
    }

    public Tf2(string location)
    {
        Root = Path.GetFullPath(location);
        if (Path.GetFileName(Path.TrimEndingDirectorySeparator(Root)).Equals("tf", StringComparison.OrdinalIgnoreCase))
            Root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Root))!;
        if (!File.Exists(Compiler))
            throw new FileNotFoundException("Choose the Team Fortress 2 folder that contains bin/studiomdl.exe.", Compiler);
        misc = new Vpk(Path.Combine(Game, "tf2_misc_dir.vpk"));
        materialArchives = new Lazy<Vpk[]>(() => new[]
        {
            Path.Combine(Game, "tf2_textures_dir.vpk"),
            Path.Combine(Root, "hl2", "hl2_textures_dir.vpk"),
            Path.Combine(Root, "hl2", "hl2_misc_dir.vpk")
        }.Where(File.Exists).Select(path => new Vpk(path)).ToArray());
        materials = misc.Names.Where(name => name.EndsWith(".vmt", StringComparison.OrdinalIgnoreCase))
            .GroupBy(name => Path.GetFileName(name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        Catalog = LoadCatalog();
    }

    private Dictionary<string, List<Cosmetic>> LoadCatalog()
    {
        const string itemsPath = "scripts/items/items_game.txt";
        string diskSchema = Path.Combine(Game, itemsPath);
        var schema = KeyValues.Parse(File.Exists(diskSchema) ? File.ReadAllText(diskSchema) :
            Encoding.UTF8.GetString(misc.Read(itemsPath)))["items_game"]
            ?? throw new InvalidDataException("items_game.txt does not contain an items_game block.");
        var prefabs = schema["prefabs"];
        var items = schema["items"] ?? throw new InvalidDataException("TF2 item schema is missing its items list.");
        KeyValues? translations = LoadNames();
        var byClass = Classes.ToDictionary(player => player.Key, _ => new List<Cosmetic>());
        foreach (var (key, item) in items.Children)
        {
            if (!int.TryParse(key, out int id)) continue;
            var definition = new[] { item }.Concat(Inherited(item, prefabs, new HashSet<string>(StringComparer.OrdinalIgnoreCase))).ToArray();
            string? Field(string name) => definition.Select(node => node.Get(name)).FirstOrDefault(value => value != null);
            string? itemClass = Field("item_class");
            bool wearable = itemClass == "tf_wearable" || itemClass?.StartsWith("tf_wearable_", StringComparison.Ordinal) == true;
            if (!wearable || Field("item_slot") is not ("head" or "misc") || Field("hidden") == "1") continue;

            string? token = Field("item_name")?.TrimStart('#');
            string name = (token is null ? null : translations?.Get(token)) ?? Field("name") ?? token ?? $"Item {id}";
            var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in definition.Reverse())
            {
                foreach (var (group, value) in node["visuals"]?["player_bodygroups"]?.Children ?? [])
                    if (int.TryParse(value.Value, out int variant)) groups[group] = variant;
            }
            int? TeamSkin(string team) => SkinIndex(definition.Select(node => node[$"visuals_{team}"]?.Get("skin"))
                .FirstOrDefault(value => value != null));
            int? red = TeamSkin("red"), blue = TeamSkin("blu");
            var styleDefinitions = definition.SelectMany(node => node["visuals"]?["styles"]?.Children ?? [])
                .Where(pair => int.TryParse(pair.Key, out int number) && number >= 0)
                .GroupBy(pair => int.Parse(pair.Key), pair => pair.Value).OrderBy(group => group.Key).ToArray();

            var usedBy = definition.Select(node => node["used_by_classes"]).FirstOrDefault(node => node != null);
            foreach (var player in Classes)
            {
                if (usedBy != null && (usedBy.Get(player.Key) ?? usedBy.Get("all_class") ?? usedBy.Get("all")) is null or "0")
                    continue;
                string? model = FindPlayerModel(definition, player);
                var styles = new List<CosmeticStyle>();
                foreach (var style in styleDefinitions)
                {
                    string? styleModel = FindPlayerModel(style, player, isStyle: true) ?? model;
                    if (styleModel == null) continue;

                    string? StyleField(string field) => style.Select(node => node.Get(field)).FirstOrDefault(value => value != null);
                    string? styleName = StyleField("name");
                    if (styleName?.StartsWith('#') == true) styleName = translations?.Get(styleName[1..]);
                    int? commonSkin = SkinIndex(StyleField("skin"));
                    styles.Add(new(style.Key, styleName, styleModel, commonSkin ?? SkinIndex(StyleField("skin_red")) ?? 0,
                        commonSkin ?? SkinIndex(StyleField("skin_blu")) ?? 0, StyleBodygroups(style, groups)));
                }
                if (model != null && styles.Count > 0 && styles[0].Number != 0)
                    styles.Insert(0, new(0, null, model, red, blue, groups));

                if (styles.FirstOrDefault() is { } first)
                    byClass[player.Key].Add(new(id, name, first.Model, first.Red, first.Blue, first.Bodygroups) { Styles = styles });
                else if (model != null)
                    byClass[player.Key].Add(new(id, name, model, red, blue, groups));
            }
        }
        return byClass.ToDictionary(entry => entry.Key, entry => entry.Value
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.Id)
            .DistinctBy(item => (item.Name, item.Model, item.Red, item.Blue, Groups: BodygroupSignature(item.Bodygroups),
                Styles: string.Join('|', item.Styles.Select(style =>
                    (style.Number, style.Name, style.Model, style.Red, style.Blue, BodygroupSignature(style.Bodygroups))))))
            .ToList());
    }

    private static int? SkinIndex(string? value) => int.TryParse(value, out int skin) && skin >= 0 ? skin : null;

    private static Dictionary<string, int> StyleBodygroups(IEnumerable<KeyValues> style, Dictionary<string, int> defaults)
    {
        var groups = new Dictionary<string, int>(defaults, defaults.Comparer);
        foreach (var node in style.Reverse())
        {
            foreach (var (group, _) in node["additional_hidden_bodygroups"]?.Children ?? [])
                groups[group] = 1;
            foreach (var (group, value) in node["additional_forced_bodygroups"]?.Children ?? [])
                if (int.TryParse(value.Value, out int variant)) groups[group] = variant;
        }
        return groups;
    }

    private static string BodygroupSignature(Dictionary<string, int> groups) => string.Join(',',
        groups.OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => $"{group.Key.ToLowerInvariant()}={group.Value}"));

    private KeyValues? LoadNames()
    {
        const string path = "resource/tf_english.txt";
        string local = Path.Combine(Game, path);
        byte[]? bytes = File.Exists(local) ? File.ReadAllBytes(local) : misc.Has(path) ? misc.Read(path) : null;
        if (bytes == null) return null;
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes), detectEncodingFromByteOrderMarks: true);
            return KeyValues.Parse(reader.ReadToEnd())["lang"]?["Tokens"];
        }
        catch (InvalidDataException) { return null; }
    }

    private static IEnumerable<KeyValues> Inherited(KeyValues item, KeyValues? prefabs, HashSet<string> seen)
    {
        // Source applies the first prefab last when more than one defines the same key.
        foreach (string name in (item.Get("prefab") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!seen.Add(name) || prefabs?[name] is not { } prefab) continue;
            yield return prefab;
            foreach (var parent in Inherited(prefab, prefabs, seen)) yield return parent;
        }
    }

    private string? FindPlayerModel(IEnumerable<KeyValues> definition, PlayerClass player, bool isStyle = false)
    {
        foreach (var node in definition)
        {
            string? shared = ValidateModel(node.Get("model_player"));
            if (isStyle && shared != null) return shared;
            foreach (var perClass in new[] { node["model_player_per_class_red"], node["model_player_per_class"] }.OfType<KeyValues>())
            {
                foreach (string suffix in player.ItemSuffixes.Prepend(player.Key).Distinct())
                    if (ValidateModel(perClass.Get(suffix)) is { } model) return model;
                string? basename = perClass.Get("basename");
                if (basename != null)
                    foreach (string suffix in player.ItemSuffixes)
                        if (ValidateModel(basename.Replace("%s", suffix, StringComparison.Ordinal)) is { } model) return model;
            }
            if (shared != null) return shared;
        }
        return null;
    }

    private string? ValidateModel(string? value)
    {
        string path = value?.Replace('\\', '/').ToLowerInvariant() ?? "";
        return path.StartsWith("models/") && path.EndsWith(".mdl") && misc.Has(path) ? path : null;
    }

    public string ExtractModel(string model, string directory)
    {
        Directory.CreateDirectory(directory);
        string stem = model[..^4];
        foreach (string extension in new[] { ".mdl", ".vvd", ".dx90.vtx", ".dx80.vtx", ".sw.vtx", ".vtx", ".phy", ".ani" })
        {
            string path = stem + extension;
            if (misc.Has(path)) File.WriteAllBytes(Path.Combine(directory, Path.GetFileName(path)), misc.Read(path));
        }
        return Path.Combine(directory, Path.GetFileName(model));
    }

    public string? FindMaterial(string name, IEnumerable<string> directories, string model)
    {
        string value = name.Replace('\\', '/').TrimStart('/');
        if (!value.EndsWith(".vmt", StringComparison.OrdinalIgnoreCase)) value += ".vmt";
        string modelFolder = model[..model.LastIndexOf('/')];
        foreach (string directory in directories.Prepend("").Append(modelFolder))
        {
            string folder = directory.Replace('\\', '/').Trim('/');
            string? candidate = VirtualPath("materials/" + (folder.Length > 0 ? folder + "/" : "") + value);
            if (candidate != null && HasMaterial(candidate)) return candidate;
        }
        if (!materials.TryGetValue(Path.GetFileName(value), out var matches)) return null;
        return matches.Length == 1 ? matches[0] : matches
            .OrderByDescending(path => CommonPrefix(modelFolder, path["materials/".Length..]))
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase).First();
    }

    public bool HasMaterial(string path) => misc.Has(path) || File.Exists(Path.Combine(Game, path));

    public byte[]? ReadMaterialAsset(string path)
    {
        string loose = Path.Combine(Game, path);
        if (File.Exists(loose)) return File.ReadAllBytes(loose);
        if (misc.Has(path)) return misc.Read(path);
        foreach (var archive in materialArchives.Value)
            if (archive.Has(path)) return archive.Read(path);
        loose = Path.Combine(Root, "hl2", path);
        return File.Exists(loose) ? File.ReadAllBytes(loose) : null;
    }

    private static int CommonPrefix(string left, string right) => left.Split('/').Zip(right.Split('/'))
        .TakeWhile(pair => pair.First.Equals(pair.Second, StringComparison.OrdinalIgnoreCase)).Count();

    internal static string? VirtualPath(string path)
    {
        var segments = new List<string>();
        foreach (string segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment != "..") { segments.Add(segment); continue; }
            if (segments.Count <= 1) return null;
            segments.RemoveAt(segments.Count - 1);
        }
        return string.Join('/', segments);
    }
}

internal sealed class Vpk
{
    private sealed record Entry(ushort Archive, uint Offset, uint Length, byte[] Preload);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly string index;
    private readonly long inlineOffset;
    public IEnumerable<string> Names => entries.Keys;

    public Vpk(string path)
    {
        index = path;
        using var reader = new BinaryReader(File.OpenRead(index), Encoding.UTF8);
        if (reader.ReadUInt32() != 0x55aa1234) throw new InvalidDataException($"Invalid VPK header: {index}");
        uint version = reader.ReadUInt32();
        uint treeLength = reader.ReadUInt32();
        int headerLength = version switch { 1 => 12, 2 => 28, _ => throw new InvalidDataException($"Unsupported VPK version {version}.") };
        inlineOffset = headerLength + (long)treeLength;
        reader.BaseStream.Position = headerLength;
        using var tree = new BinaryReader(new MemoryStream(reader.ReadBytes(checked((int)treeLength))), Encoding.UTF8);
        for (string extension; (extension = ReadName(tree)).Length != 0;)
        for (string folder; (folder = ReadName(tree)).Length != 0;)
        for (string file; (file = ReadName(tree)).Length != 0;)
        {
            tree.ReadUInt32(); // CRC
            ushort preload = tree.ReadUInt16();
            ushort archive = tree.ReadUInt16();
            uint offset = tree.ReadUInt32();
            uint length = tree.ReadUInt32();
            if (tree.ReadUInt16() != 0xffff) throw new InvalidDataException("Invalid VPK directory entry.");
            string name = (folder == " " ? "" : folder + "/") + file + (extension == " " ? "" : "." + extension);
            entries[name] = new(archive, offset, length, tree.ReadBytes(preload));
        }
    }

    private static string ReadName(BinaryReader reader)
    {
        var name = new StringBuilder();
        for (char next; (next = reader.ReadChar()) != '\0';) name.Append(next);
        return name.ToString();
    }

    public bool Has(string path) => entries.ContainsKey(path);

    public byte[] Read(string path)
    {
        if (!entries.TryGetValue(path, out var entry)) throw new FileNotFoundException($"Missing in TF2 VPK: {path}");
        byte[] bytes = new byte[checked((int)entry.Length + entry.Preload.Length)];
        entry.Preload.CopyTo(bytes, 0);
        if (entry.Length == 0) return bytes;
        bool inline = entry.Archive == 0x7fff;
        string archive = inline ? index : index[..^"_dir.vpk".Length] + $"_{entry.Archive:D3}.vpk";
        using var stream = File.OpenRead(archive);
        stream.Position = entry.Offset + (inline ? inlineOffset : 0);
        stream.ReadExactly(bytes.AsSpan(entry.Preload.Length));
        return bytes;
    }
}
