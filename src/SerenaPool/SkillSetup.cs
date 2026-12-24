using System.Text;

namespace SerenaPool;

internal sealed class SkillSetup
{
    private readonly bool interactive;
    private readonly string? option;
    private readonly HashSet<string> kept = new(PoolSettings.PathComparer);
    private readonly Dictionary<string, string?> backups = new(PoolSettings.PathComparer);

    private SkillSetup(bool interactive, string? option)
    {
        this.interactive = interactive;
        this.option = option;
        using var stream = typeof(SkillSetup).Assembly.GetManifestResourceStream("SerenaPool.Skill")!;
        using var reader = new StreamReader(stream);
        Source = reader.ReadToEnd();
    }

    public string Source { get; }
    public bool HasInstallations => backups.Count > 0;

    public static SkillSetup? ParseOptions(ref string[] args, bool interactive)
    {
        var options = args.Where(arg => arg is "--keep-skill" or "--overwrite-skill").ToArray();
        if (options.Length > 1 || options.Length == 1 && args.Any(arg => arg is "--mcp-only" or "--mcp-json"))
            throw new ArgumentException(LocalText("InvalidSkillOptions"));
        if (options.Length == 1)
            args = args.Where(arg => arg != options[0]).ToArray();
        return args.FirstOrDefault() == "--mcp-only" ? null : new(interactive, options.FirstOrDefault());
    }

    public bool Stage(SetupFiles files, string path, string owners, string? priorVersion, string? priorSource,
        List<string> conflicts)
    {
        var file = files.Read(path);
        if (file.Original is { } existing)
        {
            var managed = priorSource is not null && existing.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(priorSource));
            if (option == "--keep-skill" || !managed && option is null && !Confirm(owners, path, priorVersion, conflicts))
            {
                kept.Add(path);
                return false;
            }
        }

        file.Set(Encoding.UTF8.GetBytes(Source));
        backups.Add(path, files.BackUp(file));
        return true;
    }

    private bool Confirm(string owners, string path, string? priorVersion, List<string> conflicts)
    {
        var reason = priorVersion is null
            ? LocalText("SkillUnmanaged", owners, path)
            : LocalText("SkillEdited", owners, path, priorVersion);
        if (!interactive)
        {
            conflicts.Add(reason + " " + LocalText("SkillDecisionRequired"));
            return false;
        }

        Console.Error.WriteLine(reason);
        while (true)
        {
            Console.Error.Write(LocalText("OverwriteSkillPrompt"));
            switch (Console.ReadLine()?.Trim().ToLowerInvariant())
            {
                case "y" or "yes" or "是": return true;
                case null or "" or "n" or "no" or "否": return false;
            }
        }
    }

    public void PrintResult(string path)
    {
        Console.WriteLine(LocalText(kept.Contains(path) ? "SkillKept" : "SkillLine", path));
        if (backups.GetValueOrDefault(path) is { } backup)
            Console.WriteLine(LocalText("SkillBackupLine", backup));
    }
}
