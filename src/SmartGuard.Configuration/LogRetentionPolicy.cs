namespace SmartGuard.Configuration;

public sealed record LogRetentionPolicy(
  long MaxBytes,
  int RetainDays,
  int MaxArchiveFiles,
  long MaxDirectoryBytes)
{
  private const long DefaultMaxBytes = 1_048_576;
  private const long MinConfiguredMaxBytes = 64 * 1024;

  public static LogRetentionPolicy FromGuardConfig(GuardConfig config)
    => new(
      config.LogMaxBytes <= 0 ? DefaultMaxBytes : Math.Max(MinConfiguredMaxBytes, config.LogMaxBytes),
      Math.Clamp(config.LogRetentionDays, 1, 365),
      Math.Max(0, config.LogMaxArchiveFiles),
      Math.Max(0L, config.LogDirectoryMaxBytes));
}
