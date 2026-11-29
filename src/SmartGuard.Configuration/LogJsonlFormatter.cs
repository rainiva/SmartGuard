using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SmartGuard.Configuration;

public static class LogJsonlFormatter
{
  private static readonly JsonWriterOptions WriterOptions = new()
  {
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    MaxDepth = 64,
  };

  public static string FormatLine(LogEvent logEvent)
  {
    // High-priority admission also formats the crash ring on the caller.
    // The fixed schema must not discover reflection metadata on its first event.
    var buffer = new ArrayBufferWriter<byte>(1024);
    using var writer = new Utf8JsonWriter(buffer, WriterOptions);
    try { WritePayload(writer, logEvent); }
    catch (InvalidOperationException ex) when (writer.CurrentDepth >= WriterOptions.MaxDepth)
    {
      // JsonSerializer previously exposed depth overflow as JsonException.
      // Keep that public failure category while the low-level writer is local.
      throw new JsonException("Log event exceeds the maximum JSON depth of 64.", ex);
    }
    writer.Flush();
    return Encoding.UTF8.GetString(buffer.WrittenSpan);
  }

  public static bool TryParseLine(string logLine, out LogEvent? logEvent)
    => TryParseEvent(logLine, out logEvent);

  public static bool TryParseEvent(string logLine, out LogEvent? logEvent)
  {
    logEvent = null;
    if (string.IsNullOrWhiteSpace(logLine))
      return false;

    var trimmed = logLine.TrimStart();
    if (!trimmed.StartsWith('{'))
      return false;

    try
    {
      using var document = JsonDocument.Parse(trimmed);
      if (!TryReadStructuredEvent(document.RootElement, out var parsed))
        return false;

      logEvent = parsed;
      return true;
    }
    catch (Exception ex) when (ex is JsonException or FormatException or OverflowException)
    {
      return false;
    }
  }

  internal static bool TryReadStructuredEvent(JsonElement root, out LogEvent logEvent)
  {
    logEvent = null!;
    if (root.ValueKind != JsonValueKind.Object)
      return false;

    if (!root.TryGetProperty("schemaVersion", out var schemaVersionElement)
        || schemaVersionElement.ValueKind != JsonValueKind.Number
        || !schemaVersionElement.TryGetInt32(out var schemaVersion)
        || schemaVersion != LogEvent.CurrentSchemaVersion)
      return false;

    if (!root.TryGetProperty("eventId", out var eventIdElement)
        || eventIdElement.ValueKind != JsonValueKind.String)
      return false;

    if (!root.TryGetProperty("timestamp", out var timestampElement)
        || timestampElement.ValueKind != JsonValueKind.String
        || !DateTimeOffset.TryParse(timestampElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
      return false;

    if (!root.TryGetProperty("severity", out var severityElement)
        || severityElement.ValueKind != JsonValueKind.String)
      return false;

    if (!root.TryGetProperty("component", out var componentElement)
        || componentElement.ValueKind != JsonValueKind.String)
      return false;

    if (!root.TryGetProperty("channel", out var channelElement)
        || channelElement.ValueKind != JsonValueKind.String)
      return false;

    if (!root.TryGetProperty("message", out var messageElement)
        || messageElement.ValueKind != JsonValueKind.String)
      return false;

    var properties = ReadProperties(root);
    logEvent = new LogEvent(
      LogEvent.CurrentSchemaVersion,
      eventIdElement.GetString()!,
      timestamp.ToUniversalTime(),
      LogSeverityParser.Parse(severityElement.GetString()),
      componentElement.GetString()!,
      channelElement.GetString()!,
      ReadOptionalString(root, "eventName"),
      messageElement.GetString()!,
      ReadException(root),
      ReadOptionalString(root, "operationId"),
      ReadOptionalString(root, "traceId"),
      ReadOptionalString(root, "spanId"),
      ReadOptionalString(root, "userActionId"),
      ReadOptionalInt(root, "processId"),
      ReadOptionalInt(root, "threadId"),
      properties);
    return true;
  }

  private static void WritePayload(Utf8JsonWriter writer, LogEvent logEvent)
  {
    writer.WriteStartObject();
    writer.WriteNumber("schemaVersion", logEvent.SchemaVersion);
    writer.WriteString("eventId", logEvent.EventId);
    // Keep the existing round-trip text, including seven fractional digits.
    writer.WriteString("timestamp", logEvent.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
    writer.WriteString("severity", logEvent.Severity.ToString());
    writer.WriteString("component", logEvent.Component);
    writer.WriteString("channel", logEvent.Channel);
    writer.WriteString("message", logEvent.Message);

    if (logEvent.EventName is not null)
      writer.WriteString("eventName", logEvent.EventName);
    if (logEvent.Exception is not null)
    {
      writer.WritePropertyName("exception");
      WriteExceptionPayload(writer, logEvent.Exception);
    }
    if (logEvent.OperationId is not null)
      writer.WriteString("operationId", logEvent.OperationId);
    if (logEvent.TraceId is not null)
      writer.WriteString("traceId", logEvent.TraceId);
    if (logEvent.SpanId is not null)
      writer.WriteString("spanId", logEvent.SpanId);
    if (logEvent.UserActionId is not null)
      writer.WriteString("userActionId", logEvent.UserActionId);
    if (logEvent.ProcessId is not null)
      writer.WriteNumber("processId", logEvent.ProcessId.Value);
    if (logEvent.ThreadId is not null)
      writer.WriteNumber("threadId", logEvent.ThreadId.Value);
    if (logEvent.Properties.Count > 0)
    {
      writer.WriteStartObject("properties");
      foreach (var property in logEvent.Properties)
      {
        writer.WritePropertyName(property.Key);
        property.Value.WriteTo(writer);
      }
      writer.WriteEndObject();
    }
    writer.WriteEndObject();
  }

  private static void WriteExceptionPayload(Utf8JsonWriter writer, LogExceptionInfo exception)
  {
    writer.WriteStartObject();
    writer.WriteString("type", exception.Type);
    writer.WriteString("message", exception.Message);
    if (exception.StackTrace is not null)
      writer.WriteString("stackTrace", exception.StackTrace);
    if (exception.Inner is not null)
    {
      writer.WritePropertyName("inner");
      WriteExceptionPayload(writer, exception.Inner);
    }
    writer.WriteEndObject();
  }

  private static LogExceptionInfo? ReadException(JsonElement root)
  {
    if (!root.TryGetProperty("exception", out var exceptionElement)
        || exceptionElement.ValueKind != JsonValueKind.Object)
      return null;

    return ReadExceptionNode(exceptionElement);
  }

  private static LogExceptionInfo ReadExceptionNode(JsonElement node)
  {
    var type = node.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
      ? typeElement.GetString()!
      : "System.Exception";
    var message = node.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String
      ? messageElement.GetString()!
      : string.Empty;
    string? stackTrace = node.TryGetProperty("stackTrace", out var stackElement) && stackElement.ValueKind == JsonValueKind.String
      ? stackElement.GetString()
      : null;
    LogExceptionInfo? inner = node.TryGetProperty("inner", out var innerElement) && innerElement.ValueKind == JsonValueKind.Object
      ? ReadExceptionNode(innerElement)
      : null;

    return new LogExceptionInfo(type, message, stackTrace, inner);
  }

  private static IReadOnlyDictionary<string, JsonElement> ReadProperties(JsonElement root)
  {
    if (!root.TryGetProperty("properties", out var propertiesElement)
        || propertiesElement.ValueKind != JsonValueKind.Object)
      return LogEvent.EmptyProperties;

    return propertiesElement.EnumerateObject()
      .ToDictionary(property => property.Name, property => property.Value.Clone());
  }

  private static string? ReadOptionalString(JsonElement root, string propertyName)
  {
    if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.String)
      return null;
    return element.GetString();
  }

  private static int? ReadOptionalInt(JsonElement root, string propertyName)
  {
    if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.Number)
      return null;
    return element.TryGetInt32(out var value) ? value : null;
  }
}
