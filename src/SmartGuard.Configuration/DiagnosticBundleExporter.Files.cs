using System.IO.Compression;
using System.Text;

namespace SmartGuard.Configuration;

public static partial class DiagnosticBundleExporter
{
  private static void AddJsonFileEntry(string sourcePath, string entryPath, int maxBytes,
    Func<string, string> redact, ZipArchive archive, List<ManifestFileEntry> entries, CancellationToken token)
  {
    var status = "unreadable";
    long? sourceBytes = null;
    string? sanitized = null;
    try
    {
      using var stream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      sourceBytes = stream.Length;
      if (sourceBytes > maxBytes) status = "too-large";
      else
      {
        var bytes = new byte[(int)sourceBytes];
        var received = 0;
        while (received < bytes.Length)
        {
          token.ThrowIfCancellationRequested();
          var read = stream.Read(bytes, received, Math.Min(8192, bytes.Length - received));
          if (read == 0) throw new IOException("Diagnostic source changed during read.");
          received += read;
        }
        status = "redaction-failed";
        sanitized = redact(new UTF8Encoding(false, true).GetString(bytes));
        status = "included";
      }
    }
    catch (OperationCanceledException) { throw; }
    catch (FileNotFoundException) { status = "missing"; }
    catch (DirectoryNotFoundException) { status = "missing"; }
    catch { /* Fixed metadata only; never emit a raw source or exception path. */ }
    var metadata = new ManifestFileEntry(entryPath, status, false, null)
    { ReadStatus = status, SourceBytes = sourceBytes, OmittedReason = sanitized is null ? status : null };
    if (sanitized is null) entries.Add(metadata);
    else WriteTextEntry(archive, entryPath, sanitized, entries, metadata);
  }

  private static void AddOptionalRedactedFileEntry(string sourcePath, string entryPath,
    ZipArchive archive, List<ManifestFileEntry> entries, CancellationToken token)
  {
    var result = DiagnosticLogTailReader.ReadTail(sourcePath, DiagnosticLogTailReader.MaxBytes, token);
    var lines = new Queue<(string Text, int Bytes)>();
    var bytes = 0;
    var failed = false;
    var truncated = result.Truncated;
    foreach (var line in (result.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
    {
      token.ThrowIfCancellationRequested();
      try
      {
        string redacted;
        if (line.TrimStart().StartsWith('{'))
        {
          if (!LogJsonlFormatter.TryParseLine(line, out var item)) { failed = true; continue; }
          redacted = LogJsonlFormatter.FormatLine(DiagnosticRedactor.RedactEvent(item!));
        }
        else redacted = DiagnosticRedactor.RedactText(line);
        var length = Encoding.UTF8.GetByteCount(redacted) + 1;
        if (length > DiagnosticLogTailReader.MaxBytes) { truncated = true; continue; }
        lines.Enqueue((redacted, length)); bytes += length;
        while (bytes > DiagnosticLogTailReader.MaxBytes) { bytes -= lines.Dequeue().Bytes; truncated = true; }
      }
      catch { failed = true; }
    }
    var status = lines.Count == 0 && failed ? "redaction-failed" : ReadStatusCode(result.Status);
    // Maintenance is independent bounded writer work. Reader byte evidence
    // describes only the 260KiB tail read, not a legacy 1MiB repair read.
    var maintenance = SmartGuardLogWriter.MaintainSupplementalLog(sourcePath);
    var metadata = new ManifestFileEntry(entryPath, lines.Count > 0 && (truncated || failed) ? "truncated" : status, truncated || failed, null)
    { ReadStatus = status, SourceBytes = result.SourceBytes, OmittedReason = failed ? "redaction-failed" : truncated ? "byte-budget-or-partial-line" : null,
      MaintenanceCompleted = maintenance.Completed };
    if (lines.Count == 0 && (result.Status != DiagnosticReadStatus.Included || failed || truncated)) entries.Add(metadata);
    else if (lines.Count == 0) WriteTextEntry(archive, entryPath, "", entries, metadata);
    else WriteTextEntry(archive, entryPath, string.Join("\n", lines.Select(item => item.Text)) + "\n", entries, metadata);
  }

  private static string ReadStatusCode(DiagnosticReadStatus status) => status switch
  {
    DiagnosticReadStatus.Included => "included", DiagnosticReadStatus.Missing => "missing", DiagnosticReadStatus.TooLarge => "too-large",
    DiagnosticReadStatus.RedactionFailed => "redaction-failed", _ => "unreadable",
  };

  // 测试专用：每次发布尝试前调用（参数为从 0 开始的尝试序号），按当前异步流隔离，用于确定性地制造与解除外部占用。
  private static readonly AsyncLocal<Action<int>?> BeforePublishAttempt = new();
  internal static void UseBeforePublishAttemptForTests(Action<int>? hook) => BeforePublishAttempt.Value = hook;

  // 杀软/搜索索引扫描刚写好的文件时会短暂独占它；有界退避（合计约 750ms）后仍冲突才判定失败。
  private static readonly int[] PublishRetryDelaysMs = [50, 100, 200, 400];

  private static async Task PublishBundleAsync(string tempPath, string destination, bool overwrite,
    CancellationToken cancellationToken)
  {
    for (var attempt = 0; ; attempt++)
    {
      BeforePublishAttempt.Value?.Invoke(attempt);
      try
      {
        PublishBundle(tempPath, destination, overwrite);
        return;
      }
      // 只在未提交、且目标未被替换掉时重试：临时包仍在，覆盖路径下目标仍在原名（替换失败时
      // PublishBundle 已先恢复被挪走的目标）。恢复失败的异常不属于瞬态冲突，直接上抛。
      catch (IOException ex) when (attempt < PublishRetryDelaysMs.Length && IsTransientPublishConflict(ex)
        && File.Exists(tempPath) && (!overwrite || File.Exists(destination)))
      {
        await Task.Delay(PublishRetryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
      }
    }
  }

  // 0x20/0x21：共享/锁定冲突；0x497/0x498/0x499：ReplaceFile 在指定备份文件时报告的
  // UNABLE_TO_REMOVE_REPLACED / UNABLE_TO_MOVE_REPLACEMENT / UNABLE_TO_MOVE_REPLACEMENT_2。
  private static bool IsTransientPublishConflict(IOException ex)
    => ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
      or unchecked((int)0x80070497) or unchecked((int)0x80070498) or unchecked((int)0x80070499);

  private static void PublishBundle(string tempPath, string destination, bool overwrite)
  {
    if (!File.Exists(destination)) { File.Move(tempPath, destination); return; }
    if (!overwrite) throw new IOException("Diagnostic destination appeared without overwrite permission.");
    var backup = tempPath + ".recovery.bak";
    try { File.Replace(tempPath, destination, backup); }
    catch
    {
      // No delete-and-move fallback. If replacement displaced the destination,
      // restore its same-directory backup; a failed restore leaves it intact.
      if (File.Exists(backup) && !File.Exists(destination))
      {
        try { File.Move(backup, destination); }
        catch { throw new IOException("Diagnostic publication failed; recovery backup retained: " + backup); }
      }
      throw;
    }
    TryDeleteFile(backup);
  }
}
