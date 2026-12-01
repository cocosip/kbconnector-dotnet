using System;
using System.Collections.Generic;
using System.IO;

namespace KingbaseConnector;

/// <summary>Resolves the startup password from the connection string, the process environment and a passfile.</summary>
internal static class KingbaseCredentials
{
    internal const string PasswordVariable = "PGPASSWORD";
    internal const string PassfileVariable = "PGPASSFILE";

    /// <summary>Explicit password first, then <c>PGPASSWORD</c>, then the passfile entry for the target database.</summary>
    internal static string Resolve(KingbaseConnectionStringBuilder settings, Func<string, string?>? lookup = null)
    {
        if (!string.IsNullOrEmpty(settings.Password)) return settings.Password;
        lookup ??= Environment.GetEnvironmentVariable;
        var inherited = lookup(PasswordVariable);
        if (!string.IsNullOrEmpty(inherited)) return inherited!;
        var file = string.IsNullOrEmpty(settings.Passfile) ? lookup(PassfileVariable) : settings.Passfile;
        if (string.IsNullOrEmpty(file)) return "";
        RequirePrivateFile(file!);
        return Find(File.ReadAllLines(file!), settings.Host, settings.Port, settings.Database, settings.Username) ?? "";
    }

    /// <summary>The first matching entry; <c>*</c> matches any field and an empty field matches only an empty target.</summary>
    internal static string? Find(IEnumerable<string> lines, string host, int port, string database, string username)
    {
        foreach (var line in lines)
        {
            var fields = Split(line);
            if (fields is null) continue;
            if (!Matches(fields[0], host) || !Matches(fields[1], port.ToString()) || !Matches(fields[2], database) || !Matches(fields[3], username))
                continue;
            return fields[4];
        }
        return null;
    }

    static bool Matches(string pattern, string value) => pattern == "*" || pattern == value;

    /// <summary>Splits five colon-separated fields, honoring <c>\:</c> and <c>\\</c>; the password keeps unescaped colons.</summary>
    static string[]? Split(string line)
    {
        if (line.Length == 0 || line[0] == '#') return null;
        var fields = new List<string>(5);
        var current = new System.Text.StringBuilder();
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '\\' && index + 1 < line.Length)
            {
                current.Append(line[++index]);
                continue;
            }
            if (character == ':' && fields.Count < 4)
            {
                fields.Add(current.ToString());
                current.Clear();
                continue;
            }
            current.Append(character);
        }
        fields.Add(current.ToString());
        return fields.Count == 5 ? fields.ToArray() : null;
    }

    static void RequirePrivateFile(string path)
    {
#if NET6_0_OR_GREATER
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var groupOrOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if ((File.GetUnixFileMode(path) & groupOrOther) != 0)
                throw new InvalidOperationException("The passfile must not be accessible by group or other users.");
        }
        catch (PlatformNotSupportedException) { }
#endif
    }
}
