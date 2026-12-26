using Crux.Models;

namespace Crux.Storage;

/// <summary>
/// 目录定位。所有持久数据固定在「程序根\Data」下：
/// 主程序用 Data\CSharp，工具共享 Data\tools；不读写 AppData、用户目录或工程内隐藏目录。
/// </summary>
public sealed class PathService
{
    public string ScriptDir { get; }
    public string ProjectDir { get; }
    public string LocalRoot { get; }
    public string RunRoot { get; }
    public string DataRoot { get; }
    public string SessionsDir => Path.Combine(DataRoot, "sessions");
    public string ExportsDir => Path.Combine(DataRoot, "exports");
    public string VectorDir => Path.Combine(DataRoot, "vectorstore");
    public string VectorIndexPath => Path.Combine(VectorDir, "index.bin");
    public string VectorMetaPath => Path.Combine(VectorDir, "meta.sqlite");
    public string ProjectionDbPath => Path.Combine(DataRoot, "facts.sqlite");
    public string FactStorePath => Path.Combine(DataRoot, "facts.json");
    public string ModelMetaPath => Path.Combine(DataRoot, "model-meta.json");
    public string SettingsPath => Path.Combine(DataRoot, "llama-tui.settings.json");
    public string LogPath => Path.Combine(DataRoot, "llama-tui.log");
    public string ErrorLogPath => Path.Combine(DataRoot, "llama-tui.err");
    public string NotesPath => Path.Combine(DataRoot, "notes.md");
    /// <summary>输入历史（跨启动保留的 ↑ 历史），只存用户输入过的文本，不含敏感凭据以外字段。</summary>
    public string InputHistoryPath => Path.Combine(DataRoot, "input-history.json");
    /// <summary>交互实例互斥锁文件：防止两个窗口同时写 settings.json 与会话文件互相覆盖。</summary>
    public string InstanceLockPath => Path.Combine(DataRoot, "crux.lock");
    public string TempDir => Path.Combine(DataRoot, "tmp");
    public string ToolDataDir => Path.Combine(LocalRoot, "Data", "tools");
    public string ModelsDir => Path.Combine(RunRoot, "models");

    /// <summary>调试模式专用目录：用例、运行结果与审计日志都落在这里，不与正常会话混放。</summary>
    public string DebugRoot => Path.Combine(DataRoot, "debug");
    public string DebugCasesDir => Path.Combine(DebugRoot, "cases");
    public string DebugRunsDir => Path.Combine(DebugRoot, "runs");
    public string DebugAuditPath => Path.Combine(DebugRoot, "audit.log");
    public string DebugTraceDir => Path.Combine(DebugRoot, "trace");
    public string DebugBaselinePath => Path.Combine(DebugRoot, "baseline.json");

    public PathService(string scriptDir = null, string dataRoot = null)
    {
        ScriptDir = scriptDir ?? AppContext.BaseDirectory;
        ProjectDir = ResolveProjectDir(ScriptDir);
        LocalRoot = ResolveLocalRoot(ScriptDir, ProjectDir);
        RunRoot = ResolveRunRoot(ScriptDir);

        DataRoot = !string.IsNullOrWhiteSpace(dataRoot)
            ? Path.GetFullPath(dataRoot)
            : Path.Combine(LocalRoot, "Data", "CSharp");
    }

    /// <summary>
    /// 找到便携程序根（数据放在它的 Data\CSharp 下）。源码树里 csharp 只是实现目录，
    /// 程序根取它的上级，两个实现才能共用同一份 Data；发布版认 powershell 标记目录 / Crux.cmd / TUI.cmd，保证数据跟着程序走。
    /// </summary>
    private static string ResolveLocalRoot(string scriptDir, string projectDir)
    {
        string sourceRoot = SourceTreeRoot(projectDir);
        if (sourceRoot != null) return sourceRoot;

        foreach (var start in new[] { scriptDir, Environment.CurrentDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 10 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Crux.cmd")) ||
                    File.Exists(Path.Combine(dir.FullName, "TUI.cmd")) ||
                    Directory.Exists(Path.Combine(dir.FullName, "模型启动")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return projectDir;
    }

    private static readonly string[] ProjectFileNames = { "TUI.csproj", "Crux.csproj" };
    /// <summary>
    /// 识别仓库布局：工程目录名是 csharp，上级目录里还有 powershell 或 Data。
    /// 命中时程序根取上级目录，否则按独立发布处理。
    /// </summary>
    private static string SourceTreeRoot(string projectDir)
    {
        if (string.IsNullOrEmpty(projectDir) || !HasProjectFile(projectDir)) return null;
        string trimmed = projectDir.TrimEnd(Path.DirectorySeparatorChar);
        if (!Path.GetFileName(trimmed).Equals("csharp", StringComparison.OrdinalIgnoreCase)) return null;

        string parent = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return null;
        bool sibling = Directory.Exists(Path.Combine(parent, "powershell")) || Directory.Exists(Path.Combine(parent, "Data"));
        return sibling ? parent : null;
    }


    private static bool HasProjectFile(string dir) =>
        !string.IsNullOrEmpty(dir) && ProjectFileNames.Any(n => File.Exists(Path.Combine(dir, n)));

    /// <summary>向上寻找包含工程文件的目录；发布版没有工程文件时退回脚本目录。</summary>
    private static string ResolveProjectDir(string scriptDir)
    {
        var dir = new DirectoryInfo(scriptDir);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (HasProjectFile(dir.FullName)) return dir.FullName;
            dir = dir.Parent;
        }
        return scriptDir;
    }

    /// <summary>向上最多 6 层寻找含 models 目录的“运行根”，找不到则退回脚本目录。</summary>
    private static string ResolveRunRoot(string scriptDir)
    {
        var dir = new DirectoryInfo(scriptDir);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            string models = Path.Combine(dir.FullName, "models");
            if (Directory.Exists(models)) return dir.FullName;
            dir = dir.Parent;
        }
        return scriptDir;
    }

    public void EnsureDirectories()
    {
        foreach (var d in new[] { DataRoot, SessionsDir, ExportsDir, VectorDir, TempDir, ToolDataDir })
        {
            try
            {
                Directory.CreateDirectory(d);
            }
            catch (Exception ex)
            {
                throw new TuiError("E9001", "目录创建失败", $"{d}：{ex.Message}", "检查磁盘权限");
            }
        }
        CleanStaleTemp();
        MigrateLegacySessions();
    }

    /// <summary>
    /// 早期版本把数据写在工程目录的 Data 下，与现在的「程序根\Data\CSharp」不同。
    /// 新目录还没有会话时把旧会话复制过来，避免升级后看不到历史对话；旧文件原位保留，不删除。
    /// </summary>
    private void MigrateLegacySessions()
    {
        try
        {
            string legacy = Path.Combine(ProjectDir, "Data");
            if (!Directory.Exists(legacy)) return;
            if (string.Equals(Path.GetFullPath(legacy).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(DataRoot).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                return;
            if (!Directory.Exists(SessionsDir) || Directory.EnumerateFiles(SessionsDir, "*.json").Any()) return;

            string legacySessions = Path.Combine(legacy, "sessions");
            if (!Directory.Exists(legacySessions)) return;

            int copied = 0;
            foreach (string file in Directory.EnumerateFiles(legacySessions, "*.json"))
            {
                try
                {
                    string target = Path.Combine(SessionsDir, Path.GetFileName(file));
                    if (File.Exists(target)) continue;
                    File.Copy(file, target);
                    copied++;
                }
                catch
                {
                    // 单个文件复制失败不影响启动，下次启动还会重试
                }
            }
            foreach (string name in new[] { "facts.json", "llama-tui.settings.json" })
            {
                try
                {
                    string from = Path.Combine(legacy, name);
                    string to = Path.Combine(DataRoot, name);
                    if (File.Exists(from) && !File.Exists(to)) File.Copy(from, to);
                }
                catch
                {
                    // 配置类文件迁移失败只影响外观，忽略
                }
            }
            if (copied > 0)
            {
                try
                {
                    File.AppendAllText(LogPath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} INFO - 已从旧目录迁移 {copied} 个会话{Environment.NewLine}");
                }
                catch
                {
                    // 日志写不了就算了
                }
            }
        }
        catch
        {
            // 迁移属于尽力而为，任何异常都不该阻断启动
        }
    }

    /// <summary>调试模式额外需要的目录；正常启动不会创建，避免默认暴露入口。</summary>
    public void EnsureDebugDirectories()
    {
        foreach (var d in new[] { DebugRoot, DebugCasesDir, DebugRunsDir, DebugTraceDir })
        {
            try
            {
                Directory.CreateDirectory(d);
            }
            catch (Exception ex)
            {
                throw new TuiError("E9001", "调试目录创建失败", $"{d}：{ex.Message}", "检查磁盘权限");
            }
        }
    }

    /// <summary>清理崩溃残留的临时文件；只删一天前的，避免误伤正在写入的原子文件或正在编辑的回填文件。</summary>
    private void CleanStaleTemp()
    {
        var cutoff = DateTime.Now.AddDays(-1);
        foreach (var (dir, pattern) in new[]
                 {
                     (TempDir, "*.tmp"),
                     (TempDir, "crux-*.txt"),
                     (SessionsDir, "*.tmp"),
                     (ExportsDir, "*.tmp")
                 })
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (File.GetLastWriteTime(file) < cutoff) File.Delete(file);
                    }
                    catch { /* 被占用或权限不足时留给下次 */ }
                }
            }
            catch { /* 目录不存在或被锁定时忽略 */ }
        }
    }


    /// <summary>项目配置探测顺序：脚本目录 → 工程根 → 本地根 → 运行根 → 数据根。</summary>
    public IEnumerable<string> ConfigCandidates()
    {
        yield return Path.Combine(ScriptDir, "router.config.json");
        yield return Path.Combine(ProjectDir, "router.config.json");
        yield return Path.Combine(LocalRoot, "router.config.json");
        yield return Path.Combine(RunRoot, "router.config.json");
        yield return Path.Combine(DataRoot, "router.config.json");
    }

    public string ResolveConfigPath(string explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);
        foreach (var p in ConfigCandidates())
            if (File.Exists(p)) return p;
        return null;
    }
}

/// <summary>原子写入工具：先写临时文件再改名覆盖，避免半截文件。</summary>
public static class AtomicFile
{
    /// <summary>目标已存在时在扩展名前追加 -2、-3……，让同一秒的导出不会互相覆盖。</summary>
    public static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int n = 2; ; n++)
        {
            string candidate = Path.Combine(dir, $"{stem}-{n}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Gates =
        new(StringComparer.OrdinalIgnoreCase);

    public static void Write(string path, string content)
    {
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        // 同一进程内对同一目标串行化：后台线程与 UI 线程同时写会话/设置时，
        // 不会出现两个写者互相踩临时文件或覆盖对方改名结果。
        object gate = Gates.GetOrAdd(Path.GetFullPath(path), _ => new object());
        lock (gate)
        {
            // 临时文件带随机后缀：多窗口（-MultiInstance）跨进程同时写同一目标时，
            // 固定 path+".tmp" 会互相覆盖或撞锁，轻则抛 IOException，重则把对方半截内容改名上线。
            string tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            try
            {
                File.WriteAllText(tmp, content, new System.Text.UTF8Encoding(false));
                // 同卷覆盖改名（MoveFileEx REPLACE_EXISTING）本身是原子替换，且不会像 File.Replace
                // 那样在并发失败时残留 ~RF*.TMP 交换文件；跨进程短暂撞锁（杀毒/另一实例正在读）时
                // 退避重试几次，失败也不先删原文件，保证唯一一份数据不丢。
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Move(tmp, path, true);
                        return;
                    }
                    catch (IOException) when (attempt < 10)
                    {
                        Thread.Sleep(10 * (attempt + 1));
                    }
                    catch (UnauthorizedAccessException) when (attempt < 10)
                    {
                        Thread.Sleep(10 * (attempt + 1));
                    }
                }
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败留给启动清陈 */ }
                throw;
            }
        }
    }
}
