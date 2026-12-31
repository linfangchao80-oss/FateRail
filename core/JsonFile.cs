using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace GenshinMulti;

internal static class JsonFile
{
    internal static long TotalReadRetries;
    internal static long TotalWriteRetries;

    private static readonly int[] ReadRetryDelaysMs = [25, 45, 70, 100, 120];
    private static readonly int[] WriteRetryDelaysMs = [20, 40, 60, 80, 100];

    private static bool IsTransientIo(Exception ex) =>
        (ex is IOException && ex is not FileNotFoundException && ex is not DirectoryNotFoundException)
        || ex is UnauthorizedAccessException;

    // 读者持有旧文件时仍允许写者替换，读者始终看到同一版本。
    internal static string Read(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (IsTransientIo(ex))
            {
                if (attempt >= ReadRetryDelaysMs.Length)
                    throw;

                Interlocked.Increment(ref TotalReadRetries);
                Thread.Sleep(ReadRetryDelaysMs[attempt]);
            }
        }
    }

    private static void MoveWithRetry(string temp, string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (IsTransientIo(ex))
            {
                if (attempt >= WriteRetryDelaysMs.Length)
                    throw;

                Interlocked.Increment(ref TotalWriteRetries);
                Thread.Sleep(WriteRetryDelaysMs[attempt]);
            }
        }
    }

    internal static void WriteText(string path, string content)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var writer = new StreamWriter(temp, false, new UTF8Encoding(false)))
            {
                writer.Write(content);
            }
            MoveWithRetry(temp, path);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static void Write<T>(string path, T value, JsonSerializerOptions options, bool newline = false)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, options);
                if (newline)
                    stream.Write(Encoding.UTF8.GetBytes(Environment.NewLine));
            }
            MoveWithRetry(temp, path);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static Mutex CreateMutex(string name)
    {
        try
        {
            return new Mutex(false, @"Global\" + name);
        }
        catch (UnauthorizedAccessException)
        {
            return new Mutex(false, @"Local\" + name);
        }
    }

    // 手动运行和定时运行可能在不同进程中同时更新同一个文件。
    internal static void Update(string path, Action update)
    {
        var name = "GenshinMulti-" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
        using var mutex = CreateMutex(name);
        var acquired = false;
        try
        {
            acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
            if (!acquired)
                throw new TimeoutException($"等待写入超时：{path}");
        }
        catch (AbandonedMutexException)
        {
            acquired = true;
        }
        try { update(); }
        finally
        {
            if (acquired)
                mutex.ReleaseMutex();
        }
    }
}
