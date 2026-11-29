using System.IO.Pipes;
using System.Text;

namespace SmartGuard.Contracts;

public static class SingleInstanceActivation
{
  private static readonly TimeSpan ReadLineTimeout = TimeSpan.FromSeconds(2);

  /// <summary>
  /// 允许 Windows 宿主（如 Settings）注入带当前用户 SID ACL 的 NamedPipeServerStream 工厂，
  /// 使 High IL 与 Medium IL 同用户实例可跨完整性级别安全唤起。
  /// </summary>
  public static Func<string, NamedPipeServerStream>? ServerStreamFactory { get; set; }

  public static string PipeName(string component) => $"SmartGuard.{component}.Activate";

  public static bool TryNotifyExisting(string component, int timeoutMs = 500)
  {
    return TryNotifyExisting(component, string.Empty, timeoutMs);
  }

  public static bool TryNotifyExisting(string component, string argument, int timeoutMs = 500)
  {
    try
    {
      using var client = new NamedPipeClientStream(".", PipeName(component), PipeDirection.Out);
      client.Connect(timeoutMs);
      using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
      writer.WriteLine(argument);
      return true;
    }
    catch
    {
      return false;
    }
  }

  public static void RunActivationServer(string component, Action onActivate, CancellationToken cancel)
  {
    RunActivationServer(component, _ => onActivate(), cancel);
  }

  public static void RunActivationServer(string component, Action<string> onActivate, CancellationToken cancel)
  {
    var pipeName = PipeName(component);
    while (!cancel.IsCancellationRequested)
    {
      try
      {
        using var server = ServerStreamFactory?.Invoke(pipeName) ?? new NamedPipeServerStream(
          pipeName,
          PipeDirection.In,
          1,
          PipeTransmissionMode.Byte,
          PipeOptions.Asynchronous);
        server.WaitForConnectionAsync(cancel).GetAwaiter().GetResult();
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        readCts.CancelAfter(ReadLineTimeout);
        using var reader = new StreamReader(server, Encoding.UTF8);
        var argument = reader.ReadLineAsync(readCts.Token).AsTask().GetAwaiter().GetResult() ?? string.Empty;
        onActivate(argument);
      }
      catch (OperationCanceledException) when (cancel.IsCancellationRequested)
      {
        break;
      }
      catch (OperationCanceledException)
      {
        // 单个客户端读取超时：丢弃挂起连接并立刻重新监听，避免锁死单实例激活服务。
      }
      catch
      {
        if (cancel.IsCancellationRequested)
          break;
        Thread.Sleep(50);
      }
    }
  }
}
