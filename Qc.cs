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
        .Distinct(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> CollisionMeshFiles() => Command("$collisionmodel").Concat(Command("$collisionjoints"))
        .Select(command => tokens[command.Index + 1].Value).Distinct(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<Directive> Command(string name) => commands.GetValueOrDefault(name) ?? [];

    public string Rewrite(string target, string materialDirectory, IEnumerable<string> cosmeticMaterialFolders,
        IEnumerable<List<string>> skins, Dictionary<string, string> aliases, Dictionary<string, int> hiddenGroups,
        List<(string Name, string File)> bodyGroups)
    {
        int firstLineFeed = text.IndexOf('\n');
        string lineBreak = firstLineFeed > 0 && text[firstLineFeed - 1] == '\r' ? "\r\n" : "\n";
        var edits = new List<(int, int, string)>();

        var modelNames = Command("$modelname");
        foreach (var modelName in modelNames)
        {
            var path = tokens[modelName.Index + 1];
            edits.Add((path.Start, path.End, $"\"{target}\""));
        }
        if (!modelNames.Any()) edits.Add((0, 0, $"$modelname \"{target}\"{lineBreak}{lineBreak}"));

        foreach (var lod in Command("$lod").Concat(Command("$shadowlod")))
            edits.Add((tokens[lod.Index].Start, tokens[lod.End].End, ""));

        void AppendAfter(Directive directive, string addition)
        {
            int end = tokens[directive.End].End;
            int nextLine = text.IndexOf('\n', end);
            int lineEnd = nextLine < 0 ? text.Length : nextLine;
            if (lineEnd > 0 && text[lineEnd - 1] == '\r') lineEnd--;
            bool anotherDirectiveOnLine = directive.End + 1 < tokens.Count && tokens[directive.End + 1].Start < lineEnd;
            int position = anotherDirectiveOnLine ? end : lineEnd;
            edits.Add((position, position, lineBreak + addition + (anotherDirectiveOnLine ? lineBreak : "")));
        }

        foreach (var group in Command("$bodygroup").Where(group => group.Open >= 0))
        {
            string name = tokens[group.Index + 1].Value;
            if (!hiddenGroups.TryGetValue(name, out int variant) || variant <= 0) continue;
            var meshes = ReadMeshes(group);
            if (variant >= meshes.Count) continue;
            var order = meshes.ToList();
            (order[0], order[variant]) = (order[variant], order[0]);
            string body = string.Join(lineBreak, order.Select(mesh => mesh.File.Length == 0 ? "\tblank" : $"\tstudio \"{mesh.File}\""));
            edits.Add((tokens[group.Open].End, tokens[group.Close].Start, lineBreak + body + lineBreak));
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

        var lastMesh = Command("$model").Concat(Command("$body")).Concat(Command("$bodygroup")).MaxBy(directive => directive.Index);
        if (lastMesh != null && bodyGroups.Count > 0)
        {
            var blocks = bodyGroups.Select(group => string.Join(lineBreak,
                $"$bodygroup \"{group.Name}\"", "{", $"\tstudio \"{group.File}\"", "}"));
            AppendAfter(lastMesh, lineBreak + string.Join(lineBreak + lineBreak, blocks));
        }

        static string NormalizeFolder(string path)
        {
            string normalized = string.Join('/', path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));
            return normalized.Length == 0 ? "" : normalized + "/";
        }

        var existingFolders = new HashSet<string>(MaterialFolders.Select(NormalizeFolder), StringComparer.OrdinalIgnoreCase);
        var extraFolders = cosmeticMaterialFolders.Select(NormalizeFolder).Where(folder => folder.Length > 0);
        var additions = new[] { NormalizeFolder(materialDirectory), "models/effects/" }.Concat(extraFolders)
            .Where(existingFolders.Add).Select(folder => $"$cdmaterials \"{folder}\"").ToList();

        string rows = string.Join(lineBreak, skins.Select(row =>
            "\t{ " + string.Join(' ', row.Select(material => $"\"{material}\"")) + " }"));
        var textureGroup = Command("$texturegroup").FirstOrDefault(group => group.Open >= 0);
        if (textureGroup != null)
        {
            edits.Add((tokens[textureGroup.Open].End, tokens[textureGroup.Close].Start, lineBreak + rows + lineBreak));
        }
        else
        {
            if (additions.Count > 0) additions.Add("");
            additions.AddRange(["$texturegroup \"skinfamilies\"", "{", rows, "}"]);
        }

        if (additions.Count > 0)
        {
            string block = string.Join(lineBreak, additions);
            var lastMaterial = Command("$cdmaterials").LastOrDefault();
            if (lastMaterial != null)
            {
                AppendAfter(lastMaterial, block);
            }
            else if (textureGroup != null)
            {
                int position = tokens[textureGroup.Index].Start;
                edits.Add((position, position, block + lineBreak + lineBreak));
            }
            else if (lastMesh != null)
            {
                AppendAfter(lastMesh, lineBreak + block);
            }
        }

        return ValveText.Rewrite(text, edits);
    }
}
