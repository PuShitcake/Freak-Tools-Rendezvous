using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace QcModelMaker;

internal sealed record BuildResult(string Model, string? Qc, string Log);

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

    public static string OutputPackageName(string path)
    {
        string? parent = Path.GetDirectoryName(path);
        return string.IsNullOrEmpty(parent) ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(parent);
    }

    public async Task<BuildResult> Run(PlayerClass player, IReadOnlyList<Cosmetic> cosmetics, string path,
        CancellationToken cancellation, bool keepQcFiles = true, bool exportMaterials = true)
    {
        path = ModelPath(path);
        string modelName = Path.GetFileNameWithoutExtension(path);
        string materialFolder = path.Contains('/') ? path[..(path.LastIndexOf('/') + 1)] : "";
        string progress = Path.Combine(workspace, "progress");
        string output = Path.Combine(workspace, "output", OutputPackageName(path));
        Directory.CreateDirectory(progress);
        using var buildLock = new FileStream(Path.Combine(progress, "build.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string run = Path.Combine(progress, $"{timestamp}-{player.File}-{Guid.NewGuid().ToString("N")[..6]}");
        string stage = Path.Combine(run, "staging");
        Directory.CreateDirectory(stage);
        string logPath = Path.Combine(run, "build.log");
        using var log = new StreamWriter(logPath) { AutoFlush = true };
        var qcArtifacts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
            var rows = Enumerable.Range(0, 4).Select(_ => new List<string>()).ToArray();
            var playerAliases = AddMaterials(new(playerSource, mainMeshes), true, materials, rows);
            foreach (var smd in mainMeshes) smd.ReplaceMaterials(playerAliases);

            var bodyGroups = new List<(string Name, string File)>();
            var cosmeticMaterialFolders = new List<string>();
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
                cosmeticMaterialFolders.AddRange(source.Qc.MaterialFolders);
                var meshes = source.Qc.Meshes.Where(mesh => mesh.Variant == 0 && mesh.File.Length > 0)
                    .Select(mesh => new Smd(Path.Combine(source.Qc.Folder, mesh.File))).ToList();
                if (meshes.Count == 0) throw new InvalidDataException($"{cosmetic.Name} has no visible meshes in the selected style.");
                var aliases = AddMaterials(new(source, meshes, cosmetic.Red ?? 0, cosmetic.Blue ?? 1), false, materials, rows);

                for (int index = 0; index < meshes.Count; index++)
                {
                    string name = $"{prefix}_{index + 1}";
                    string file = name + ".smd";
                    meshes[index].Rebind(Path.Combine(sourceQc.Folder, file), playerRig, prefix, aliases);
                    bodyGroups.Add((name, file));
                }
            }

            string qcFile = Path.Combine(sourceQc.Folder, modelName + ".qc");
            // Keep the source QC inspectable even if the requested filename matches it.
            if (File.Exists(qcFile))
            {
                string original = qcFile + ".source";
                File.Copy(qcFile, original);
                qcArtifacts.Add(original);
            }
            qcArtifacts.Add(qcFile);
            var physicsMaterials = sourceQc.CollisionMeshFiles()
                .SelectMany(file => new Smd(Path.Combine(sourceQc.Folder, file)).Materials())
                .Select(Qc.MaterialName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            CheckMaterialLimit(rows, physicsMaterials);
            if (exportMaterials) materials.Write(rows.SelectMany(row => row), Log, cancellation);
            File.WriteAllText(qcFile, sourceQc.Rewrite(path, materialFolder, cosmeticMaterialFolders, rows,
                playerAliases, hiddenGroups, bodyGroups));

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
            if (!keepQcFiles)
            {
                Log("Cleaning up QC files for this build.");
                DeleteQcFiles(qcArtifacts, Log);
            }
            string result = Path.GetFullPath(Path.Combine(output, "models", path));
            Log($"Done: {result}");
            return new(result, File.Exists(qcFile) ? qcFile : null, logPath);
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
            if (!keepQcFiles)
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                qcArtifacts.UnionWith(Directory.EnumerateFiles(sourceDirectory, "*", options).Where(file =>
                    file.EndsWith(".qc", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".qci", StringComparison.OrdinalIgnoreCase)));
            }
            return new(model, new Qc(qcFiles[0]));
        }
    }

    private static void DeleteQcFiles(IEnumerable<string> files, Action<string> log)
    {
        foreach (string file in files)
        {
            try { File.Delete(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                log($"Could not remove QC file '{file}': {error.Message}");
            }
        }
    }

    private static void CheckMaterialLimit(IEnumerable<List<string>> rows, string[] physicsMaterials)
    {
        // StudioMDL also registers material names from the collision mesh.
        int required = rows.SelectMany(row => row).Concat(physicsMaterials).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (required > MaterialLimit)
            throw new InvalidOperationException($"RED, BLU and Über require {required} materials. TF2 supports {MaterialLimit} per model. Select fewer cosmetics.");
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
            string? Skin(int index) => index >= 0 && index < qc.Skins.Count && column >= 0 && column < qc.Skins[index].Length
                ? qc.Skins[index][column] : null;
            string Export(string material) => stage.Add(material, qc.MaterialFolders, part.Source.Model);

            string redMaterial = Skin(part.Red) ?? reference;
            string blueMaterial = Skin(part.Blue) ?? reference;
            string original = Export(reference);
            string red = Export(redMaterial);
            string blue = Export(blueMaterial);
            aliases.Add(key, original);
            // The first QC row is the mesh-material mapping. Most stock wearables use RED as the default.
            if (!player && !red.Equals(original, StringComparison.OrdinalIgnoreCase))
                aliases[key] = red;
            if (rows[0].Contains(red, StringComparer.OrdinalIgnoreCase)) continue;
            var otherSkins = qc.Skins.Where(row => column >= 0 && column < row.Length).Select(row => row[column])
                .Where(material => !material.Equals(redMaterial, StringComparison.OrdinalIgnoreCase) &&
                    !material.Equals(blueMaterial, StringComparison.OrdinalIgnoreCase));
            string Uber(bool redTeam)
            {
                string fallback = redTeam ? "invulnfx_red" : "invulnfx_blue";
                string? material = player ? Skin(redTeam ? 2 : 3) : FindCosmeticUber(otherSkins, redTeam);
                return string.IsNullOrWhiteSpace(material) ? fallback : stage.Add(material, qc.MaterialFolders, part.Source.Model, fallback);
            }

            rows[0].Add(red);
            rows[1].Add(blue);
            rows[2].Add(Uber(true));
            rows[3].Add(Uber(false));
        }
        if (rows[0].Count == 0) throw new InvalidDataException("No mesh materials were found.");
        return aliases;
    }

    private static string? FindCosmeticUber(IEnumerable<string> materials, bool redTeam)
    {
        string? shared = null;
        foreach (string material in materials)
        {
            var words = Qc.MaterialName(material).ToLowerInvariant().Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Contains("zombie") || !words.Any(word => word is "invun" or "invuln" or "invulnfx" or "uber")) continue;
            bool red = words.Contains("red");
            bool blue = words.Contains("blue") || words.Contains("blu");
            if (redTeam ? red : blue) return material;
            if (!red && !blue) shared ??= material;
        }
        return shared;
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
    private readonly Dictionary<string, string> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> exported = new(StringComparer.OrdinalIgnoreCase);
    private static readonly char[] InvalidPathCharacters = Path.GetInvalidFileNameChars();

    public string Add(string reference, IEnumerable<string> folders, string model, string? fallback = null)
    {
        string name = Qc.MaterialName(reference);
        if (name.Equals("invulnfx_red", StringComparison.OrdinalIgnoreCase)) return "invulnfx_red";
        if (name.Equals("invulnfx_blue", StringComparison.OrdinalIgnoreCase)) return "invulnfx_blue";
        string? path = tf2.FindMaterial(reference, folders, model)?.ToLowerInvariant();
        if (path == null) return fallback ?? throw new FileNotFoundException($"Could not find the material '{reference}' for {model}.");
        if (aliases.TryGetValue(path, out string? alias)) return alias;

        string contents = Patch(path);
        if (Conflicts(name))
        {
            string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..12];
            string unique = name + "_" + id;
            name = unique;
            for (int suffix = 2; Conflicts(name); suffix++) name = unique + "_" + suffix;
        }
        pending.Add(name, path);
        aliases.Add(path, name);
        return name;

        bool Conflicts(string candidate)
        {
            string relative = Relative(candidate);
            string file = Path.Combine(output, relative);
            return pending.ContainsKey(candidate) || (!relative.Equals(path, StringComparison.OrdinalIgnoreCase) &&
                (tf2.HasMaterial(relative) || (File.Exists(file) && File.ReadAllText(file) != contents)));
        }
    }

    public void Write(IEnumerable<string> materials, Action<string> log, CancellationToken cancellation)
    {
        log("Collecting material and texture files.");
        foreach (string name in materials.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string source = pending.GetValueOrDefault(name) ?? $"materials/models/effects/{name}.vmt";
            if (!ExportAsset(source, log, cancellation))
                throw new FileNotFoundException($"Could not export the material '{source}'.");
            if (!pending.ContainsKey(name)) continue;

            string relative = Relative(name);
            if (relative.Equals(source, StringComparison.OrdinalIgnoreCase) || File.Exists(Path.Combine(output, relative))) continue;
            StageFile(relative, Encoding.UTF8.GetBytes(Patch(source)));
        }
    }

    private bool ExportAsset(string path, Action<string> log, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (exported.Contains(path)) return true;

        bool isMaterial = path.EndsWith(".vmt", StringComparison.OrdinalIgnoreCase);
        string existing = Path.Combine(output, path);
        bool keepExisting = File.Exists(existing);
        if (keepExisting && !isMaterial)
        {
            exported.Add(path);
            return true;
        }

        byte[]? contents = keepExisting ? File.ReadAllBytes(existing) : tf2.ReadMaterialAsset(path);
        if (contents == null) return false;
        exported.Add(path);
        if (!keepExisting) StageFile(path, contents);
        if (!isMaterial) return true;

        List<Token> tokens;
        try { tokens = ValveText.Read(Encoding.UTF8.GetString(contents)); }
        catch (InvalidDataException error)
        {
            log($"Could not read texture references from '{path}': {error.Message}");
            return true;
        }

        for (int index = 0; index < tokens.Count; index++)
        {
            string value = tokens[index].Value;
            if ((value.Equals("include", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("#base", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("#include", StringComparison.OrdinalIgnoreCase)) && index + 1 < tokens.Count)
            {
                string reference = tokens[++index].Value;
                string folder = path[..path.LastIndexOf('/')];
                bool relativeFirst = value.StartsWith('#');
                string? primary = AssetPath(reference, ".vmt", relativeFirst ? folder : "materials");
                string? fallback = AssetPath(reference, ".vmt", relativeFirst ? "materials" : folder);
                bool resolved = primary != null && ExportAsset(primary, log, cancellation);
                if (!resolved && (fallback == null || fallback == primary || !ExportAsset(fallback, log, cancellation)))
                    log($"Could not find the included material '{reference}' used by '{path}'.");
                continue;
            }

            // VMTs can reference detail, normal, warp and other textures under any shader parameter name.
            if (AssetPath(value, ".vtf", "materials") is { } texture)
                ExportAsset(texture, log, cancellation);
        }
        return true;
    }

    private void StageFile(string relative, byte[] contents)
    {
        string destination = Path.Combine(stage, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllBytes(destination, contents);
    }

    private static string? AssetPath(string reference, string extension, string folder)
    {
        string value = reference.Trim().Replace('\\', '/').TrimStart('/');
        if (value.Length == 0 || value[0] is '$' or '#' or '%' or '[') return null;
        if (value.Split('/').Any(segment => segment.IndexOfAny(InvalidPathCharacters) >= 0 ||
            segment.EndsWith(' ') || (segment.EndsWith('.') && segment is not ("." or "..")))) return null;
        if (!value.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) value += extension;
        if (!value.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)) value = folder + "/" + value;
        return Tf2.VirtualPath(value)?.ToLowerInvariant();
    }

    private static string Patch(string path) => $"\"Patch\"\n{{\n\t\"include\" \"{path}\"\n}}\n";
    private string Relative(string name) => $"materials/{materialFolder}{name}.vmt";
}
