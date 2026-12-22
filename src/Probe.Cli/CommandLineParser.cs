namespace Probe.Cli;

public sealed class ParsedArgs
{
    public List<string> Positionals { get; } = [];
    public Dictionary<string, List<string>> Options { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> PassThroughArgs { get; } = [];

    public bool HasFlag(string name) => Flags.Contains(name) || Options.ContainsKey(name);

    public string? GetOption(string name) =>
        Options.TryGetValue(name, out var values) && values.Count > 0 ? values[^1] : null;

    public int GetIntOption(string name, int defaultValue)
    {
        var raw = GetOption(name);
        return int.TryParse(raw, out var val) ? val : defaultValue;
    }

    public double? GetDoubleOption(string name)
    {
        var raw = GetOption(name);
        return double.TryParse(raw, out var val) ? val : null;
    }
}

public static class CommandLineParser
{
    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--project", "--solution", "--workspace", "--session", "--scenario",
        "--depth", "--top", "--method", "--type", "--namespace", "--probe",
        "--min-ms", "--format", "--output", "--buffer-capacity",
        "--pipe", "--manifest", "--id", "--name", "--phase", "--details",
        "--limit", "--baseline", "--current"
    };

    public static ParsedArgs Parse(string[] args)
    {
        var parsed = new ParsedArgs();
        var afterDoubleDash = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (afterDoubleDash)
            {
                parsed.PassThroughArgs.Add(arg);
                continue;
            }

            if (arg == "--")
            {
                afterDoubleDash = true;
                continue;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var eqIndex = arg.IndexOf('=');
                if (eqIndex > 2)
                {
                    var key = arg[..eqIndex];
                    var val = arg[(eqIndex + 1)..];
                    AddOption(parsed, key, val);
                }
                else if (ValueOptions.Contains(arg) && i + 1 < args.Length)
                {
                    AddOption(parsed, arg, args[++i]);
                }
                else
                {
                    parsed.Flags.Add(arg);
                }
            }
            else if (arg is "-h" or "-?")
            {
                parsed.Flags.Add("--help");
            }
            else
            {
                parsed.Positionals.Add(arg);
            }
        }

        return parsed;
    }

    private static void AddOption(ParsedArgs parsed, string key, string value)
    {
        if (!parsed.Options.TryGetValue(key, out var list))
        {
            list = [];
            parsed.Options[key] = list;
        }
        list.Add(value);
    }
}
