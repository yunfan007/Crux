using System.Security.Cryptography;
using System.Text;
using Crux.Models;
using Crux.Storage;

namespace Crux.Debug;

/// <summary>通过 Authorization 校验后得到的调试身份，仅用于界面落款与审计。</summary>
public sealed class DebugGrant
{
    public string Operator { get; init; } = string.Empty;
    public string SourcePath { get; init; } = string.Empty;
    public DateTimeOffset AcceptedAt { get; init; }

    public string OperatorLabel => "科工 · " + Operator;
}

/// <summary>
/// 调试模式的准入校验。门槛是程序目录下的 <c>Authorization</c> 文件（无后缀、UTF-8 无 BOM）：
///
/// <code>
/// Authorization=True
/// TestMode=True
/// Salt=1010101010101010
/// User=zhang
/// Key=&lt;Base64&gt;
/// </code>
///
/// Key = Base64( SHA256(User 的 UTF-8 字节) XOR 256 位掩码 )，
/// 掩码由 16 位 Salt 重复 16 次拼接而成（256 位 → 32 字节，高位在前）。
/// 这里只做格式校验，不构成密码学保护：拿到文件就能照抄。
/// </summary>
public static class DebugAuth
{
    public const string FileName = "Authorization";

    private const int SaltBits = 16;
    private const int UserMaxChars = 10;

    /// <summary>依次尝试的位置：可执行文件目录 → 程序根 → 数据目录。</summary>
    public static IEnumerable<string> Candidates(PathService paths)
    {
        string exeDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(exeDir)) yield return Path.Combine(exeDir, FileName);
        if (!string.IsNullOrEmpty(paths?.LocalRoot)) yield return Path.Combine(paths.LocalRoot, FileName);
        if (!string.IsNullOrEmpty(paths?.DataRoot)) yield return Path.Combine(paths.DataRoot, FileName);
    }

    /// <summary>
    /// 读取并校验 Authorization。失败时 error 给出一句人话（不含算法细节），
    /// 调用方只负责把它打印出来。
    /// </summary>
    public static bool TryLoad(PathService paths, out DebugGrant grant, out string error, out string sourcePath)
    {
        grant = null;
        error = null;
        sourcePath = Candidates(paths).FirstOrDefault(File.Exists);
        if (sourcePath == null)
        {
            error = $"未找到 {FileName} 文件";
            return false;
        }
        return TryLoadFile(sourcePath, out grant, out error);
    }

    /// <summary>只读取并校验指定文件，不做路径搜索（自检与排查时用）。</summary>
    public static bool TryLoadFile(string path, out DebugGrant grant, out string error)
    {
        grant = null;
        error = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"未找到 {FileName} 文件";
            return false;
        }

        string text;
        try
        {
            text = File.ReadAllText(path, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            error = $"{FileName} 读取失败：{ex.Message}";
            return false;
        }
        return TryParse(text, out grant, out error, path);
    }

    /// <summary>解析文本内容（独立出来便于自检直接构造）。</summary>
    public static bool TryParse(string text, out DebugGrant grant, out string error, string sourcePath = null)
    {
        grant = null;
        error = null;

        var fields = ParseFields(text);
        string Get(string key) => fields.TryGetValue(key, out var v) ? v : null;

        string authorization = Get("Authorization");
        if (authorization == null) { error = "缺少 Authorization 行"; return false; }
        if (!IsTrue(authorization)) { error = "Authorization 不是 True"; return false; }

        string testMode = Get("TestMode");
        if (testMode == null) { error = "缺少 TestMode 行"; return false; }
        if (!IsTrue(testMode)) { error = "TestMode 不是 True"; return false; }

        string salt = Get("Salt");
        if (salt == null) { error = "缺少 Salt 行"; return false; }
        if (salt.Length != SaltBits || salt.Any(c => c != '0' && c != '1'))
        {
            error = $"Salt 必须是 {SaltBits} 位二进制数字（0/1）";
            return false;
        }

        string user = Get("User");
        if (string.IsNullOrWhiteSpace(user)) { error = "User 不能为空"; return false; }
        if (user.Length > UserMaxChars) { error = $"User 不能超过 {UserMaxChars} 个字符"; return false; }

        string key = Get("Key");
        if (key == null) { error = "缺少 Key 行"; return false; }
        if (!KeyMatches(key, user, salt)) { error = "Key 与 User/Salt 不匹配"; return false; }

        grant = new DebugGrant
        {
            Operator = user.Trim(),
            SourcePath = sourcePath ?? string.Empty,
            AcceptedAt = DateTimeOffset.Now
        };
        return true;
    }

    /// <summary>按约定算法算出 Key（自检与内部核对用）。</summary>
    public static string ComputeKey(string user, string salt)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(user ?? string.Empty));
        byte[] mask = BuildMask(salt ?? string.Empty);
        var mixed = new byte[32];
        for (int i = 0; i < 32; i++) mixed[i] = (byte)(hash[i] ^ mask[i]);
        return Convert.ToBase64String(mixed);
    }

    /// <summary>16 位盐重复 16 次拼成 256 位，再按每 8 位一字节（高位在前）打包。</summary>
    private static byte[] BuildMask(string salt)
    {
        var bits = new StringBuilder(SaltBits * SaltBits);
        for (int i = 0; i < SaltBits; i++) bits.Append(salt);
        var mask = new byte[32];
        for (int i = 0; i < mask.Length; i++)
        {
            int value = 0;
            for (int j = 0; j < 8; j++) value = (value << 1) | (bits[i * 8 + j] == '1' ? 1 : 0);
            mask[i] = (byte)value;
        }
        return mask;
    }

    /// <summary>比较 Key：按字节比，容忍丢失的 Base64 填充位。</summary>
    private static bool KeyMatches(string key, string user, string salt)
    {
        byte[] want = Convert.FromBase64String(ComputeKey(user, salt));
        string actual = (key ?? string.Empty).Trim();
        string padded = actual.PadRight(actual.Length + (4 - actual.Length % 4) % 4, '=');

        var buffer = new byte[64];
        if (!Convert.TryFromBase64String(padded, buffer, out int written) || written != want.Length) return false;
        return buffer.AsSpan(0, written).SequenceEqual(want);
    }

    private static bool IsTrue(string value) =>
        value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) || value.Trim() == "1";

    /// <summary>逐行 key=value；忽略空行与 # 开头的注释行，键名大小写不敏感。</summary>
    private static Dictionary<string, string> ParseFields(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(text)) return map;

        string body = text.TrimStart('\uFEFF'); // 手滑存成带 BOM 时也能读
        foreach (string raw in body.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string name = line.Substring(0, eq).Trim();
            string value = line.Substring(eq + 1).Trim();
            if (name.Length > 0) map[name] = value;
        }
        return map;
    }
}
