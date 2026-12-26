using System.Text;

namespace Crux.Storage;

/// <summary>
/// 交互实例互斥锁：以独占写方式打开 Data 目录下的 crux.lock 并写入本进程 PID。
/// 锁由操作系统在进程退出（含崩溃、强杀）时自动释放，残留文件不会挡住下次启动，
/// 不依赖 PID 存活探测，避免 PID 复用造成误判。共享模式设为 Read 是为了让后来的实例
/// 能读到持有者 PID 写进提示里，但无法同时取得写权限。
/// </summary>
public sealed class InstanceLock : IDisposable
{
    private FileStream _stream;
    private readonly string _path;
    private bool _disposed;

    private InstanceLock(FileStream stream, string path)
    {
        _stream = stream;
        _path = path;
    }

    /// <summary>是否真正持有锁；无法创建锁文件（如无权限）时返回不持锁的空实例，不阻塞启动。</summary>
    public bool Held => _stream != null;

    /// <summary>
    /// 尝试获取实例锁：成功返回锁对象（Dispose 时释放并删除锁文件）；
    /// 已有实例持锁时返回 null，并通过 holderPid 给出对方 PID（读不到为 0）。
    /// </summary>
    public static InstanceLock TryAcquire(string lockPath, out int holderPid)
    {
        holderPid = 0;
        if (string.IsNullOrWhiteSpace(lockPath)) return new InstanceLock(null, null);
        try
        {
            string dir = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            try
            {
                stream.SetLength(0);
                byte[] pid = Encoding.UTF8.GetBytes(Environment.ProcessId.ToString());
                stream.Write(pid, 0, pid.Length);
                stream.Flush(true);
            }
            catch
            {
                // 写 PID 只用于提示，失败不影响互斥本身。
            }
            return new InstanceLock(stream, lockPath);
        }
        catch (IOException)
        {
            holderPid = ReadPid(lockPath);
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // 无权创建或打开锁文件时不阻止启动：锁用于防误覆盖，不是权限边界。
            return new InstanceLock(null, null);
        }
    }

    private static int ReadPid(string lockPath)
    {
        try
        {
            if (!File.Exists(lockPath)) return 0;
            // 持有者以 FileShare.Read 打开：读的一方必须允许读写共享才能打开同一文件。
            using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            string text = (reader.ReadToEnd() ?? string.Empty).Trim();
            return int.TryParse(text, out int pid) && pid > 0 ? pid : 0;
        }
        catch
        {
            return 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_stream == null) return;
        try { _stream.Dispose(); } catch { /* 已释放 */ }
        _stream = null;
        try { if (_path != null && File.Exists(_path)) File.Delete(_path); } catch { /* 删除失败不影响退出 */ }
    }
}