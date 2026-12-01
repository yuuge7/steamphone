using System.Net.Sockets;
using SteamKit2;
using SteamKit2.Authentication;

namespace Steamphone.Core;

public enum LoginFailure
{
    Unknown, WrongPassword, RateLimited, GuardCodeRejected, GuardExpired, TimedOut, NoInternet, SteamUnreachable,
    AccountRestricted, Refused, Cancelled
}

public sealed class LoginException(LoginFailure failure, Exception? inner = null) : Exception(failure.ToString(), inner)
{
    public LoginFailure Failure { get; } = failure;

    /// <summary>Turns Steam and network errors into a reason. Cancelled means the user or a stop request ended the login.</summary>
    public static LoginFailure Classify(Exception error, bool cancelled) => error switch
    {
        LoginException known => known.Failure,
        _ when cancelled => LoginFailure.Cancelled,
        AuthenticationException auth => FromResult(auth.Result),
        SteamLogonException logon => FromResult(logon.Result),
        // The login time limit and unanswered Steam jobs both end as cancellations.
        OperationCanceledException or TimeoutException => LoginFailure.TimedOut,
        AppException { Error: AppError.ConnectionClosed } or HttpRequestException or SocketException or IOException
            or AsyncJobFailedException => LoginFailure.SteamUnreachable,
        _ => LoginFailure.Unknown
    };

    private static LoginFailure FromResult(EResult result) => result switch
    {
        EResult.InvalidPassword or EResult.IllegalPassword or EResult.AccountNotFound => LoginFailure.WrongPassword,
        EResult.RateLimitExceeded or EResult.AccountLoginDeniedThrottle or EResult.AccountActivityLimitExceeded
            or EResult.LimitExceeded => LoginFailure.RateLimited,
        EResult.InvalidLoginAuthCode or EResult.TwoFactorCodeMismatch or EResult.TwoFactorActivationCodeMismatch
            => LoginFailure.GuardCodeRejected,
        // Steam reports FileNotFound once a pending sign-in has expired or been declined.
        EResult.Expired or EResult.ExpiredLoginAuthCode or EResult.FileNotFound => LoginFailure.GuardExpired,
        EResult.Timeout => LoginFailure.TimedOut,
        EResult.NoConnection or EResult.ConnectFailed or EResult.IOFailure or EResult.RemoteDisconnect
            or EResult.HandshakeFailed or EResult.TryAnotherCM or EResult.ServiceUnavailable or EResult.Busy
            => LoginFailure.SteamUnreachable,
        EResult.AccountDisabled or EResult.AccountLockedDown or EResult.Banned or EResult.Suspended
            => LoginFailure.AccountRestricted,
        EResult.AccessDenied or EResult.AccountLogonDenied or EResult.Revoked => LoginFailure.Refused,
        _ => LoginFailure.Unknown
    };
}
