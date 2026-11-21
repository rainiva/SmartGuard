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
    if (!File.Exists(statusPath))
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
