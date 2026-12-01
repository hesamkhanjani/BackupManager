namespace BackupManager.Services;

public class AppOptions
{
    public string DataPath { get; set; } = "data";

    public string? BackupPath { get; set; }

    public string TimeZone { get; set; } = "Asia/Tehran";
}

public class AuthOptions
{
    public string Username { get; set; } = "admin";

    public string Password { get; set; } = "";

    public string PasswordHash { get; set; } = "";

    public bool Check(string username, string password)
    {
        if (!string.Equals(username.Trim(), Username, StringComparison.Ordinal))
            return false;
        if (!string.IsNullOrEmpty(Password))
            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(password), System.Text.Encoding.UTF8.GetBytes(Password));
        return PasswordHasher.Verify(password, PasswordHash);
    }
}

public static class EnvFile
{
    public static readonly Dictionary<string, string> Aliases = new()
    {
        ["BM_USERNAME"] = "Auth:Username",
        ["BM_PASSWORD"] = "Auth:Password",
        ["BM_PASSWORD_HASH"] = "Auth:PasswordHash",
        ["BM_PORT"] = "Port",
        ["BM_DATA_PATH"] = "App:DataPath",
        ["BM_BACKUP_PATH"] = "App:BackupPath",
        ["BM_TIMEZONE"] = "App:TimeZone",
    };

    public static void Load(params string[] dirs)
    {
        foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var path = Path.Combine(dir, ".env");
            if (!File.Exists(path)) continue;
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (line.StartsWith("export ")) line = line[7..].TrimStart();
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();
                if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
                    value = value[1..^1];
                if (Environment.GetEnvironmentVariable(key) is null)
                    Environment.SetEnvironmentVariable(key, value);
            }
            return;
        }
    }

    public static Dictionary<string, string?> Overrides()
    {
        var result = new Dictionary<string, string?>();
        foreach (var (env, key) in Aliases)
            if (Environment.GetEnvironmentVariable(env) is { Length: > 0 } value)
                result[key] = value;
        if (result.Remove("Port", out var port))
            result["Urls"] = $"http://0.0.0.0:{port}";
        return result;
    }
}

public sealed record AppPaths(string DataDir, string BackupDir);
