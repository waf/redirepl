namespace Redirepl.Cli;

/// <summary>
/// Parses <c>-u redis://…</c> with redis-cli's semantics: percent-decoding, optional user and
/// password, optional database path segment, <c>rediss://</c> for TLS, and no query parameters
/// (DESIGN.md §6).
/// </summary>
internal static class RedisUri
{
    public static bool TryApply(string value, RedireplOptions options, out string error)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
        {
            error = $"Invalid URI: {value}";
            return false;
        }

        bool tls = uri.Scheme.Equals("rediss", StringComparison.OrdinalIgnoreCase);
        if (!tls && !uri.Scheme.Equals("redis", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Invalid URI scheme '{uri.Scheme}': expected redis:// or rediss://";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Query))
        {
            error = "Invalid URI: query parameters are not supported (redis-cli parity).";
            return false;
        }

        options.Connection.UseTls = tls;
        options.Connection.Host = string.IsNullOrEmpty(uri.Host) ? "127.0.0.1" : uri.Host;
        options.Connection.Port = uri.Port > 0 ? uri.Port : 6379;

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            string userInfo = uri.UserInfo;
            int separator = userInfo.IndexOf(':');
            string user = separator < 0 ? userInfo : userInfo[..separator];
            string? password = separator < 0 ? null : userInfo[(separator + 1)..];

            if (user.Length > 0)
            {
                options.Connection.User = Uri.UnescapeDataString(user);
            }

            if (password is not null)
            {
                options.Connection.Password = Uri.UnescapeDataString(password);
                options.PasswordCameFromCommandLine = true;
            }
        }

        string path = uri.AbsolutePath.Trim('/');
        if (path.Length > 0)
        {
            if (!int.TryParse(path, out int database) || database < 0)
            {
                error = $"Invalid database number in URI: {path}";
                return false;
            }

            options.Connection.Database = database;
        }

        error = "";
        return true;
    }
}
