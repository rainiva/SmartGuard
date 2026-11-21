using System.Text.Json;
using SmartGuard.Contracts;

namespace SmartGuard.Configuration;

public static class StatusJsonReader
{
  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNameCaseInsensitive = true,
  };

  public static StatusPayload? TryRead(string statusPath)
  {
    if (string.IsNullOrWhiteSpace(statusPath))
      return null;

    int[] retryDelaysMs = [10, 20, 40];
    for (var attempt = 0; attempt <= retryDelaysMs.Length; attempt++)
    {
      try
      {
        using var stream = new FileStream(statusPath, FileMode.Open, FileAccess.Read,
          FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<StatusPayload>(stream, JsonOptions);
      }
      catch (FileNotFoundException) when (attempt == 0)
      {
        // 防御极端原子替换窗口瞬态缺失；仅做一次极短重试避免缺失文件拖慢调用方。
        Thread.Sleep(retryDelaysMs[0]);
      }
      catch (DirectoryNotFoundException)
      {
        return null;
      }
      catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < retryDelaysMs.Length)
      {
        Thread.Sleep(retryDelaysMs[attempt]);
      }
      catch
      {
        return null;
      }
    }

    return null;
  }
}
