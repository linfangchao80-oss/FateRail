using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GenshinMulti;

internal static class JsonFile
{
    // 读者持有旧文件时仍允许写者替换，读者始终看到同一版本。
    internal static string Read(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static void Write<T>(string path, T value, JsonSerializerOptions options, bool newline = false)
    {
        path = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, value, options);
                if (newline) stream.Write(Encoding.UTF8.GetBytes(Environment.NewLine));
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    // 手动运行和定时运行可能在不同进程中同时更新同一个文件。
    internal static void Update(string path, Action update)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()));
        using var mutex = new Mutex(false, @"Global\GenshinMulti-" + Convert.ToHexString(key));
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(10)))
                throw new TimeoutException($"等待写入超时：{path}");
        }
        catch (AbandonedMutexException)
        {
            // 前一个进程意外退出，当前线程已获得锁，重新读取磁盘版本。
        }
        try { update(); }
        finally { mutex.ReleaseMutex(); }
    }
}
