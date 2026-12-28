using System.Globalization;
using System.Text;

namespace QcModelMaker;

internal sealed class Qc
{
    internal record Directive(int Index, int End, int Open, int Close);
    internal record Mesh(string File, string? Group, int Variant);
    private readonly string text;
    private readonly List<Token> tokens;
    private readonly Dictionary<string, List<Directive>> commands = new(StringComparer.OrdinalIgnoreCase);
    public string Folder { get; }
    public List<string> MaterialFolders { get; } = [];
    public List<string[]> Skins { get; } = [];
    public List<Mesh> Meshes { get; } = [];

    public Qc(string file)
    {
        Folder = Path.GetDirectoryName(file)!;
        text = File.ReadAllText(file);
        tokens = ValveText.Read(text);
        for (int index = 0; index < tokens.Count; index++)
        {
            Token token = tokens[index];
            if (token.Is("{"))
            {
                index = Closing(tokens, index);
                continue;
            }
            if (token.Quoted || !token.Value.StartsWith('$')) continue;
            string command = token.Value.ToLowerInvariant();
            int parameters = command switch
            {
                "$modelname" or "$cdmaterials" or "$texturegroup" or "$bodygroup" or "$lod" or
                    "$collisionmodel" or "$collisionjoints" => 1,
                "$model" or "$body" => 2,
                "$shadowlod" => 0,
                _ => -1
            };
            if (parameters < 0 || index + parameters >= tokens.Count) continue;
            int end = index + parameters;
            int open = end + 1 < tokens.Count && tokens[end + 1].Is("{") ? end + 1 : -1;
            int close = open < 0 ? -1 : Closing(tokens, open);
            if (!commands.TryGetValue(command, out var matches)) commands[command] = matches = [];
            var directive = new Directive(index, close < 0 ? end : close, open, close);
            matches.Add(directive);
            switch (command)
            {
                case "$cdmaterials":
                    MaterialFolders.Add(tokens[index + 1].Value);
                    break;
                case "$texturegroup" when open >= 0:
                    ReadSkins(directive);
                    break;
                case "$model":
                case "$body":
                    Meshes.Add(new(tokens[index + 2].Value, null, 0));
                    break;
                case "$bodygroup" when open >= 0:
                    Meshes.AddRange(ReadMeshes(directive));
                    break;
            }
            index = directive.End;
        }
    }

    private void ReadSkins(Directive command)
    {
        for (int index = command.Open + 1; index < command.Close; index++)
        {
            if (!tokens[index].Is("{")) continue;
            int end = Closing(tokens, index);
            Skins.Add(tokens.GetRange(index + 1, end - index - 1).Select(token => token.Value).ToArray());
            index = end;
        }
    }

    private List<Mesh> ReadMeshes(Directive group)
    {
        var meshes = new List<Mesh>();
        string name = tokens[group.Index + 1].Value;
        for (int index = group.Open + 1; index < group.Close; index++)
        {
            if (tokens[index].Is("blank")) meshes.Add(new("", name, meshes.Count));
            else if (tokens[index].Is("studio"))
                meshes.Add(new(tokens[++index].Value, name, meshes.Count));
        }
        return meshes;
    }

    private static int Closing(List<Token> tokens, int opening)
    {
        int depth = 1;
        for (int i = opening + 1; i < tokens.Count; i++)
        {
            if (tokens[i].Is("{")) depth++;
            if (tokens[i].Is("}") && --depth == 0) return i;
        }
        throw new InvalidDataException("Unclosed QC block.");
    }

    public static string MaterialName(string token)
    {
        string name = Path.GetFileName(token.Replace('\\', '/'));
        return name.EndsWith(".vmt", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    public IEnumerable<string> BaseMeshFiles() => Meshes.Select(mesh => mesh.File).Where(file => file.Length != 0)
        .Concat(Command("$lod").Concat(Command("$shadowlod")).SelectMany(LodReplacements).Select(replacement => replacement.To))
        .Distinct(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> CollisionMeshFiles() => Command("$collisionmodel").Concat(Command("$collisionjoints"))
        .Select(command => tokens[command.Index + 1].Value).Distinct(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<(float Range, string From, string To)> LodMeshes()
    {
        foreach (var lod in Command("$lod"))
        {
            if (!float.TryParse(tokens[lod.Index + 1].Value, CultureInfo.InvariantCulture, out float range)) continue;
            foreach (var (from, to) in LodReplacements(lod)) yield return (range, from, to);
        }
    }

    private IEnumerable<(string From, string To)> LodReplacements(Directive lod)
    {
        for (int index = lod.Open + 1; index + 2 < lod.Close; index++)
            if (tokens[index].Is("replacemodel")) yield return (tokens[index + 1].Value, tokens[index + 2].Value);
    }

    private IEnumerable<Directive> Command(string name) => commands.GetValueOrDefault(name) ?? [];

    public string Rewrite(string target, string materialDirectory, string skins, Dictionary<string, string> aliases,
        Dictionary<string, int> hiddenGroups, List<(string Name, string File)> bodies,
        Dictionary<string, List<(float Range, string File)>> cosmeticLods)
    {
        var edits = new List<(int, int, string)>();
        foreach (string command in new[] { "$modelname", "$cdmaterials", "$texturegroup" })
            foreach (var directive in Command(command))
                edits.Add((tokens[directive.Index].Start, tokens[directive.End].End, ""));

        foreach (var group in Command("$bodygroup").Where(group => group.Open >= 0))
        {
            string name = tokens[group.Index + 1].Value;
            if (!hiddenGroups.TryGetValue(name, out int variant) || variant <= 0) continue;
            var meshes = ReadMeshes(group);
            if (variant >= meshes.Count) continue;
            var order = meshes.ToList();
            (order[0], order[variant]) = (order[variant], order[0]);
            string body = string.Join('\n', order.Select(mesh => mesh.File.Length == 0 ? "\tblank" : $"\tstudio \"{mesh.File}\""));
            edits.Add((tokens[group.Open].End, tokens[group.Close].Start, "\n" + body + "\n"));
        }

        void Rename(int index)
        {
            var token = tokens[index];
            if (aliases.TryGetValue(MaterialName(token.Value), out string? alias) && alias != token.Value)
                edits.Add((token.Start, token.End, $"\"{alias}\""));
        }

        foreach (var model in Command("$model").Where(model => model.Open >= 0))
            for (int index = model.Open + 1; index + 6 < model.Close; index++)
                if (tokens[index].Is("eyeball")) Rename(index + 6);

        // Attach each cosmetic LOD to the nearest matching player LOD threshold.
        foreach (var lod in Command("$lod").Concat(Command("$shadowlod")).Where(lod => lod.Open >= 0))
        {
            for (int index = lod.Open + 1; index + 2 < lod.Close; index++)
            {
                if (!tokens[index].Is("replacematerial")) continue;
                Rename(index + 1);
                Rename(index + 2);
            }
            if (tokens[lod.Index].Is("$shadowlod")) continue;
            if (!float.TryParse(tokens[lod.Index + 1].Value, CultureInfo.InvariantCulture, out float range)) continue;
            var replacements = new StringBuilder();
            foreach (var (file, levels) in cosmeticLods)
            {
                string? candidate = levels.LastOrDefault(level => level.Range <= range).File;
                if (candidate == null) continue;
                replacements.AppendLine($"\treplacemodel \"{file}\" \"{candidate}\"");
            }
            if (replacements.Length > 0) edits.Add((tokens[lod.Close].Start, tokens[lod.Close].Start, replacements.ToString()));
        }

        string remaining = ValveText.Rewrite(text, edits).Trim();
        var header = new StringBuilder()
            .AppendLine($"$modelname \"{target}\"")
            .AppendLine()
            .AppendLine($"$cdmaterials \"{materialDirectory}\"")
            .AppendLine("$cdmaterials \"models/effects/\"")
            .AppendLine()
            .AppendLine(skins)
            .AppendLine();
        // Meshes must be declared after any axis and origin options but before the first LOD.
        string bodyCommands = string.Join(Environment.NewLine, bodies.Select(body => $"$body \"{body.Name}\" \"{body.File}\""));
        if (bodyCommands.Length == 0) return header.Append(remaining).AppendLine().ToString();
        int lodIndex = remaining.IndexOf("\n$lod ", StringComparison.OrdinalIgnoreCase);
        if (lodIndex < 0) lodIndex = remaining.IndexOf("\n$sequence ", StringComparison.OrdinalIgnoreCase);
        if (lodIndex < 0) lodIndex = remaining.Length;
        return header.Append(remaining.AsSpan(0, lodIndex)).AppendLine().AppendLine()
            .AppendLine(bodyCommands).Append(remaining.AsSpan(lodIndex)).AppendLine().ToString();
    }
}
