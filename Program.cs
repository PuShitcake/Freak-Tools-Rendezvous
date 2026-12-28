using System.Net.Http;
using System.Security.Cryptography;

namespace QcModelMaker;

internal static class Program
{
    internal const string AppName = "Freak Tools Rendezvous";

    [STAThread]
    private static int Main(string[] args)
    {
        string workspace = AppContext.BaseDirectory;
        for (DirectoryInfo? folder = new(workspace); folder != null; folder = folder.Parent)
        {
            if (!File.Exists(Path.Combine(folder.FullName, "FreakToolsRendezvous.csproj"))) continue;
            workspace = folder.FullName;
            break;
        }
        if (args.FirstOrDefault() == "--build") return CommandLine(workspace, args).GetAwaiter().GetResult();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm(workspace));
        return 0;
    }

    private static async Task<int> CommandLine(string workspace, string[] args)
    {
        Directory.CreateDirectory(Path.Combine(workspace, "progress"));
        using var log = new StreamWriter(Path.Combine(workspace, "progress", "command.log")) { AutoFlush = true };
        try
        {
            if (args.Length < 3) throw new ArgumentException("Usage: --build <class> <relative-model.mdl> [cosmetic item IDs...]");
            var player = Tf2.Classes.FirstOrDefault(player => new[] { player.Key, player.File }
                .Contains(args[1], StringComparer.OrdinalIgnoreCase)) ?? throw new ArgumentException($"Unknown class: {args[1]}");
            var game = new Tf2(Tf2.Discover() ?? throw new DirectoryNotFoundException("Steam's TF2 installation was not found."));
            var picked = args.Skip(3).Select(id => game.Catalog[player.Key].FirstOrDefault(item => item.Id.ToString() == id)
                ?? throw new ArgumentException($"Cosmetic {id} is not available for {player.Name}.")).ToList();
            string tool = await Crowbar.Get(workspace, log.WriteLine, CancellationToken.None);
            await new ModelBuild(game, workspace, tool, log.WriteLine).Run(player, picked, args[2], CancellationToken.None);
            return 0;
        }
        catch (Exception error)
        {
            log.WriteLine(error);
            return 1;
        }
    }
}

internal static class Crowbar
{
    private const string Executable = "CrowbarCommandLineDecomp.exe";
    private const string ExpectedHash = "337D2DB16E8D6331927D3B2334805C11757CC9C6A519B69B489DA73A8C26B066";
    private const string Release = "https://github.com/Fer3D/Crowbar-Command-Line-UPDATED/releases/download/0.74/";
    private const string License = "https://raw.githubusercontent.com/Fer3D/Crowbar-Command-Line-UPDATED/main/License";

    public static async Task<string> Get(string workspace, Action<string> log, CancellationToken cancellation)
    {
        string folder = Path.Combine(workspace, "tools");
        string tool = Path.Combine(folder, Executable);
        if (File.Exists(tool))
        {
            if (!Verified(await File.ReadAllBytesAsync(tool, cancellation)))
                throw new InvalidDataException($"The Crowbar CLI file does not match the expected release: {tool}");
            return tool;
        }

        log("Downloading Crowbar CLI 0.74 from GitHub...");
        Directory.CreateDirectory(folder);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        byte[] bytes = await http.GetByteArrayAsync(Release + Executable, cancellation);
        if (!Verified(bytes)) throw new InvalidDataException("Downloaded Crowbar CLI failed its release integrity check.");
        string license = await http.GetStringAsync(License, cancellation);
        await File.WriteAllTextAsync(Path.Combine(folder, "Crowbar-License.txt"), license, cancellation);
        string temporary = Path.Combine(folder, Guid.NewGuid() + ".download");
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, cancellation);
            File.Move(temporary, tool, overwrite: true);
            return tool;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static bool Verified(byte[] contents) =>
        Convert.ToHexString(SHA256.HashData(contents)).Equals(ExpectedHash, StringComparison.Ordinal);
}
