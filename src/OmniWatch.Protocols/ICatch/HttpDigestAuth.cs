using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OmniWatch.Protocols.ICatch;

public static partial class HttpDigestAuth
{
    public static string BuildBasicHeaderValue(string username, string password)
    {
        var raw = Encoding.UTF8.GetBytes($"{username}:{password}");
        return $"Basic {Convert.ToBase64String(raw)}";
    }

    public static string? TryBuildDigestHeaderValue(
        string wwwAuthenticateHeader,
        string method,
        string uri,
        string username,
        string password,
        int nonceCount = 1)
    {
        if (string.IsNullOrWhiteSpace(wwwAuthenticateHeader))
            return null;

        var trimmed = wwwAuthenticateHeader.Trim();
        if (!trimmed.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase))
            return null;

        var parms = ParseChallengeParameters(trimmed["Digest ".Length..]);
        if (!parms.TryGetValue("realm", out var realm) ||
            !parms.TryGetValue("nonce", out var nonce))
        {
            return null;
        }

        parms.TryGetValue("qop", out var qopRaw);
        parms.TryGetValue("algorithm", out var algorithm);
        parms.TryGetValue("opaque", out var opaque);

        var cnonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var nc = nonceCount.ToString("x8");

        var ha1 = Md5Hex($"{username}:{realm}:{password}");
        if (string.Equals(algorithm, "MD5-sess", StringComparison.OrdinalIgnoreCase))
        {
            ha1 = Md5Hex($"{ha1}:{nonce}:{cnonce}");
        }

        var ha2 = Md5Hex($"{method}:{uri}");

        string response;
        var useAuthQop = !string.IsNullOrWhiteSpace(qopRaw) &&
                         qopRaw.Split(',', StringSplitOptions.TrimEntries)
                               .Any(q => q.Equals("auth", StringComparison.OrdinalIgnoreCase));

        if (useAuthQop)
        {
            response = Md5Hex($"{ha1}:{nonce}:{nc}:{cnonce}:auth:{ha2}");
        }
        else
        {
            response = Md5Hex($"{ha1}:{nonce}:{ha2}");
        }

        var sb = new StringBuilder();
        sb.Append($"Digest username=\"{username}\", realm=\"{realm}\", nonce=\"{nonce}\", uri=\"{uri}\"");
        if (useAuthQop)
        {
            sb.Append($", qop=auth, nc={nc}, cnonce=\"{cnonce}\"");
        }
        sb.Append($", response=\"{response}\"");
        if (!string.IsNullOrWhiteSpace(opaque))
        {
            sb.Append($", opaque=\"{opaque}\"");
        }
        if (!string.IsNullOrWhiteSpace(algorithm))
        {
            sb.Append($", algorithm={algorithm}");
        }

        return sb.ToString();
    }

    private static Dictionary<string, string> ParseChallengeParameters(string input)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in ParamRegex().Matches(input))
        {
            var key = m.Groups["k"].Value;
            var val = m.Groups["q"].Success ? m.Groups["q"].Value : m.Groups["v"].Value;
            result[key] = val;
        }
        return result;
    }

    private static string Md5Hex(string text)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(bytes);
    }

    [GeneratedRegex(@"(?<k>[A-Za-z0-9_\-]+)\s*=\s*(?:""(?<q>[^""]*)""|(?<v>[^,\s]+))", RegexOptions.Compiled)]
    private static partial Regex ParamRegex();
}
