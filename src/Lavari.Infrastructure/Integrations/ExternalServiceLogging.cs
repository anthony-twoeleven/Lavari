using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Lavari.Infrastructure.Integrations;

internal static class ExternalServiceLogging
{
    public static void LogFailure(
        ILogger logger,
        string service,
        string operation,
        string failureKind,
        int? statusCode = null,
        string? exceptionType = null,
        LogLevel level = LogLevel.Error)
    {
        logger.Log(
            level,
            "External integration failure (Service={Service}, Operation={Operation}, FailureKind={FailureKind}, StatusCode={StatusCode}, ExceptionType={ExceptionType}, TraceId={TraceId}).",
            service,
            operation,
            failureKind,
            statusCode,
            exceptionType,
            Activity.Current?.TraceId.ToString());
    }
}
