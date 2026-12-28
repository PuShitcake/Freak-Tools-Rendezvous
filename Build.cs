using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace QcModelMaker;

internal sealed record BuildResult(string Model, string Qc, string Log);

internal sealed class ModelBuild(Tf2 tf2, string workspace, string decompiler, Action<string> report)
{
    private const int MaterialLimit = 32;
    private sealed record Source(string Model, Qc Qc);
    private sealed record SkinPart(Source Source, List<Smd> Meshes, int Red = 0, int Blue = 1);

    public static string ModelPath(string input)
    {
        string path = input.Trim().Replace('\\', '/').ToLowerInvariant();
        if (!path.EndsWith(".mdl")) throw new ArgumentException("The output path must end in .mdl.");
        if (path.Length > 120 || path.Split('/').Any(part => !Regex.IsMatch(part, @"^[a-z0-9_][a-z0-9_. -]*$") ||
            part.EndsWith('.') || part.EndsWith(' ') || Regex.IsMatch(part, @"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|$)")))
            throw new ArgumentException("Enter a relative model path using letters, digits, spaces, periods, underscores or hyphens.");
        return path;
    }

    public async Task<BuildResult> Run(PlayerClass player, IReadOnlyList<Cosmetic> cosmetics, string path, CancellationToken cancellation)
    {
        path = ModelPath(path);
        string modelName = Path.GetFileNameWithoutExtension(path);
        string materialFolder = path.Contains('/') ? path[..(path.LastIndexOf('/') + 1)] : "";
        string progress = Path.Combine(workspace, "progress");
        string output = Path.Combine(workspace, "output");
        Directory.CreateDirectory(progress);
        using var buildLock = new FileStream(Path.Combine(progress, "build.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string run = Path.Combine(progress, $"{timestamp}-{player.File}-{Guid.NewGuid().ToString("N")[..6]}");
        string stage = Path.Combine(run, "staging");
        Directory.CreateDirectory(stage);
        string logPath = Path.Combine(run, "build.log");
        using var log = new StreamWriter(logPath) { AutoFlush = true };
        void Log(string message)
        {
            log.WriteLine(message);
            report(message);
        }
        Log($"Work folder: {run}");
        Log($"Building {player.Name} with {cosmetics.Count} cosmetic(s): {path}");

        try
        {
            var playerSource = await Decompile($"models/player/{player.File}.mdl", "player");
            var sourceQc = playerSource.Qc;
            var mainMeshes = sourceQc.BaseMeshFiles().Select(file => new Smd(Path.Combine(sourceQc.Folder, file))).ToList();
            if (mainMeshes.Count == 0) throw new InvalidDataException("The player QC has no reference meshes.");

            var playerRig = mainMeshes[0].ReadRig();
            var materials = new MaterialStage(tf2, stage, output, materialFolder);
            int skinCount = Math.Max(4, sourceQc.Skins.Count);
            var rows = Enumerable.Range(0, skinCount).Select(_ => new List<string>()).ToArray();
            var playerAliases = AddMaterials(new(playerSource, mainMeshes), true, materials, rows);
            foreach (var smd in mainMeshes) smd.ReplaceMaterials(playerAliases);

            var bodies = new List<(string Name, string File)>();
            var lods = new Dictionary<string, List<(float Range, string File)>>(StringComparer.OrdinalIgnoreCase);
            var hiddenGroups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cosmetic in cosmetics)
            {
                cancellation.ThrowIfCancellationRequested();
                Log($"Adding {cosmetic.Name} ({cosmetic.Id})");
                foreach (var (group, variant) in cosmetic.Bodygroups)
                    if (variant != 0) hiddenGroups[group] = variant;
                string choice = $"{cosmetic.Model}|{cosmetic.Red}|{cosmetic.Blue}";
                if (!seen.Add(choice)) continue;

                string prefix = $"item_{cosmetic.Id}";
                var source = await Decompile(cosmetic.Model, prefix);
                var meshes = source.Qc.Meshes.Where(mesh => mesh.Variant == 0 && mesh.File.Length > 0).ToArray();
                if (meshes.Length == 0) throw new InvalidDataException($"{cosmetic.Name} has no visible meshes in its default style.");
                var replacements = source.Qc.LodMeshes().Where(lod => meshes.Any(mesh => mesh.File == lod.From)).ToArray();
                var geometry = meshes.Select(mesh => mesh.File).Concat(replacements.Select(lod => lod.To))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(file => file, file => new Smd(Path.Combine(source.Qc.Folder, file)), StringComparer.OrdinalIgnoreCase);
                var aliases = AddMaterials(new(source, geometry.Values.ToList(),
                    cosmetic.Red ?? 0, cosmetic.Blue ?? 1), false, materials, rows);

                for (int index = 0; index < meshes.Length; index++)
                {
                    string name = $"{prefix}_{index + 1}";
                    string file = name + ".smd";
                    geometry[meshes[index].File].Rebind(Path.Combine(sourceQc.Folder, file), playerRig, prefix, aliases);
                    bodies.Add((name, file));
                    var levels = new List<(float Range, string File)>();
                    foreach (var replacement in replacements.Where(lod => lod.From == meshes[index].File).OrderBy(lod => lod.Range))
                    {
                        string lod = $"{name}_lod{levels.Count + 1}.smd";
                        geometry[replacement.To].Rebind(Path.Combine(sourceQc.Folder, lod), playerRig, prefix, aliases);
                        levels.Add((replacement.Range, lod));
                    }
                    if (levels.Count > 0) lods.Add(file, levels);
                }
            }

            string qcFile = Path.Combine(sourceQc.Folder, modelName + ".qc");
            // Keep the source QC inspectable even if the requested filename matches it.
            if (File.Exists(qcFile)) File.Copy(qcFile, qcFile + ".source");
            var physicsMaterials = sourceQc.CollisionMeshFiles()
                .SelectMany(file => new Smd(Path.Combine(sourceQc.Folder, file)).Materials())
                .Select(Qc.MaterialName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            FitMaterials(rows, physicsMaterials, Log);
            materials.Write(rows.SelectMany(row => row));
            string skinTable = "$texturegroup \"skinfamilies\"\n{\n" +
                string.Join('\n', rows.Select(row => "\t{ " + string.Join(' ', row.Select(name => $"\"{name}\"")) + " }")) + "\n}";
            File.WriteAllText(qcFile, sourceQc.Rewrite(path, materialFolder, skinTable, playerAliases, hiddenGroups, bodies, lods));

            cancellation.ThrowIfCancellationRequested();
            string stageModel = Path.Combine(stage, "models", path);
            Directory.CreateDirectory(Path.GetDirectoryName(stageModel)!);
            WriteGameInfo(stage);
            Log($"Compiling {qcFile}");
            int exit = await RunTool(tf2.Compiler, ["-nop4", "-game", stage, qcFile], sourceQc.Folder, Log, cancellation);
            string modelStem = stageModel[..^4];
            if (exit != 0 || !File.Exists(stageModel) || !File.Exists(modelStem + ".vvd") || !File.Exists(modelStem + ".dx90.vtx"))
                throw new InvalidOperationException($"StudioMDL did not produce the complete model (exit {exit}). See build.log.");

            cancellation.ThrowIfCancellationRequested();
            Publish(stage, output, run);
            string result = Path.GetFullPath(Path.Combine(output, "models", path));
            Log($"Done: {result}");
            return new(result, qcFile, logPath);
        }
        catch (Exception error)
        {
            Log(error.Message);
            throw;
        }

        async Task<Source> Decompile(string model, string name)
        {
            cancellation.ThrowIfCancellationRequested();
            string sourceDirectory = Path.Combine(run, name);
            Directory.CreateDirectory(sourceDirectory);
            string input = tf2.ExtractModel(model, Path.Combine(run, "input", name));
            Log($"Decompiling {model}");
            int exit = await RunTool(decompiler, ["-p", input, "-o", sourceDirectory], sourceDirectory, Log, cancellation);
            var qcFiles = Directory.GetFiles(sourceDirectory, "*.qc");
            if (exit != 0 || qcFiles.Length != 1)
                throw new InvalidOperationException($"Crowbar did not produce a QC for {model} (exit {exit}).");
            return new(model, new Qc(qcFiles[0]));
        }
    }

    private static void FitMaterials(List<string>[] rows, string[] physicsMaterials, Action<string> log)
    {
        // StudioMDL also registers material names from the collision mesh.
        int Count(IEnumerable<List<string>> skins) => skins.SelectMany(row => row).Concat(physicsMaterials)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        int required = Count(rows.Take(4));
        if (required > MaterialLimit)
            throw new InvalidOperationException($"RED, BLU and Über require {required} materials. TF2 supports {MaterialLimit} per model. Select fewer cosmetics.");
        if (Count(rows) <= MaterialLimit) return;

        // Stock player models end with the four Halloween zombie variants.
        if (rows.Length >= 8)
        {
            Array.Copy(rows, 0, rows, rows.Length - 4, 4);
            log("Using the regular RED, BLU and Über materials in the optional zombie skins to stay within TF2's material limit.");
        }
        if (Count(rows) <= MaterialLimit) return;

        // Spy's disguise mask variants occur in RED and BLU pairs between the standard and zombie skins.
        for (int skin = 4; skin + 1 < rows.Length - 4 && Count(rows) > MaterialLimit; skin += 2)
        {
            rows[skin] = rows[0];
            rows[skin + 1] = rows[1];
        }
        log("Using the default team materials for disguise skin variants that exceed TF2's material limit.");
    }

    private static Dictionary<string, string> AddMaterials(SkinPart part, bool player,
        MaterialStage stage, IReadOnlyList<List<string>> rows)
    {
        var qc = part.Source.Qc;
        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (qc.Skins.Count > 0)
            for (int column = 0; column < qc.Skins[0].Length; column++)
                columns.TryAdd(Qc.MaterialName(qc.Skins[0][column]), column);

        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string reference in part.Meshes.SelectMany(mesh => mesh.Materials()))
        {
            string key = Qc.MaterialName(reference);
            if (aliases.ContainsKey(key)) continue;
            int column = columns.GetValueOrDefault(key, -1);
            string Skin(int index) => index >= 0 && index < qc.Skins.Count && column >= 0 && column < qc.Skins[index].Length
                ? qc.Skins[index][column] : reference;
            string Export(string material) => stage.Add(material, qc.MaterialFolders, part.Source.Model);

            string original = Export(reference);
            string red = Export(Skin(part.Red));
            string blue = Export(Skin(part.Blue));
            aliases.Add(key, original);
            // The first QC row is the mesh-material mapping. Most stock wearables use RED as the default.
            if (!player && !red.Equals(original, StringComparison.OrdinalIgnoreCase))
                aliases[key] = red;
            if (rows[0].Contains(red, StringComparer.OrdinalIgnoreCase)) continue;
            rows[0].Add(red);
            rows[1].Add(blue);
            rows[2].Add("invulnfx_red");
            rows[3].Add("invulnfx_blue");
            for (int index = 4; index < rows.Count; index++)
                rows[index].Add(player ? Export(Skin(index)) : index % 2 == 0 ? red : blue);
        }
        if (rows[0].Count == 0) throw new InvalidDataException("No mesh materials were found.");
        return aliases;
    }

    private void WriteGameInfo(string stage)
    {
        string game = tf2.Game.Replace('\\', '/');
        File.WriteAllText(Path.Combine(stage, "gameinfo.txt"), $$"""
            "GameInfo"
            {
                "game" "{{Program.AppName}}"
                "FileSystem"
                {
                    "SteamAppId" "440"
                    "SearchPaths"
                    {
                        "game+mod+game_write+mod_write+default_write_path" "|gameinfo_path|."
                        "game" "{{game}}/tf2_misc.vpk"
                        "game" "{{game}}/tf2_textures.vpk"
                        "game" "{{game}}"
                        "gamebin" "{{game}}/bin"
                    }
                }
            }
            """);
    }

    private static void Publish(string stage, string output, string run)
    {
        var committed = new List<(string Destination, string? Previous)>();
        try
        {
            foreach (string folder in new[] { "materials", "models" })
            {
                string source = Path.Combine(stage, folder);
                if (!Directory.Exists(source)) continue;
                foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                    .OrderBy(file => Path.GetExtension(file).Equals(".mdl", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
                {
                    string relative = Path.GetRelativePath(stage, file);
                    string destination = Path.Combine(output, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    if (File.Exists(destination))
                    {
                        string backup = Path.Combine(run, "previous", relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                        File.Replace(file, destination, backup);
                        committed.Add((destination, backup));
                    }
                    else
                    {
                        File.Move(file, destination);
                        committed.Add((destination, null));
                    }
                }
            }
        }
        catch
        {
            foreach (var (destination, previous) in committed.AsEnumerable().Reverse())
            {
                if (previous == null) File.Delete(destination);
                else File.Move(previous, destination, overwrite: true);
            }
            throw;
        }
    }

    private static async Task<int> RunTool(string executable, string[] arguments, string directory,
        Action<string> log, CancellationToken cancellation)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        log(Path.GetFileName(executable) + " " + string.Join(" ", arguments.Select(argument => $"\"{argument}\"")));
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var messages = new List<string>();
        async Task Read(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
                lock (messages) messages.Add(line);
        }
        var stdout = Read(process.StandardOutput);
        var stderr = Read(process.StandardError);
        try
        {
            await process.WaitForExitAsync(cancellation);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        finally
        {
            await Task.WhenAll(stdout, stderr);
            foreach (string line in messages) log(line);
        }
        return process.ExitCode;
    }
}

internal sealed class MaterialStage(Tf2 tf2, string stage, string output, string materialFolder)
{
    private readonly Dictionary<string, string> aliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> pending = new(StringComparer.OrdinalIgnoreCase);

    public string Add(string reference, IEnumerable<string> folders, string model)
    {
        string name = Qc.MaterialName(reference);
        if (name.Equals("invulnfx_red", StringComparison.OrdinalIgnoreCase)) return "invulnfx_red";
        if (name.Equals("invulnfx_blue", StringComparison.OrdinalIgnoreCase)) return "invulnfx_blue";
        string path = tf2.FindMaterial(reference, folders, model)
            ?? throw new FileNotFoundException($"Could not find the material '{reference}' for {model}.");
        if (aliases.TryGetValue(path, out string? alias)) return alias;

        string contents = $"\"Patch\"\n{{\n\t\"include\" \"{path}\"\n}}\n";
        string relative = Relative(name);
        if (Conflicts(name))
        {
            string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..12];
            string unique = name + "_" + id;
            name = unique;
            for (int suffix = 2; Conflicts(name); suffix++) name = unique + "_" + suffix;
            relative = Relative(name);
        }
        pending.Add(name, relative.Equals(path, StringComparison.OrdinalIgnoreCase) ? null : contents);
        aliases.Add(path, name);
        return name;

        bool Conflicts(string candidate)
        {
            string file = Path.Combine(output, Relative(candidate));
            return pending.ContainsKey(candidate) || (File.Exists(file) && File.ReadAllText(file) != contents);
        }
    }

    public void Write(IEnumerable<string> materials)
    {
        foreach (string name in materials.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!pending.TryGetValue(name, out string? contents) || contents == null) continue;
            string destination = Path.Combine(stage, Relative(name));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllText(destination, contents);
        }
    }

    private string Relative(string name) => $"materials/{materialFolder}{name}.vmt";
}
