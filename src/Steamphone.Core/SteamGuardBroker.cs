using SteamKit2.Authentication;

namespace Steamphone.Core;

public enum GuardPrompt { DeviceCode, EmailCode, ApproveOnPhone }
public sealed record GuardChallenge(GuardPrompt Prompt, string? Email = null, bool PreviousCodeWrong = false)
{
    public bool RequiresCode => Prompt != GuardPrompt.ApproveOnPhone;
}

public sealed class SteamGuardBroker : IAuthenticator
{
    private readonly object sync = new();
    private TaskCompletionSource<string>? pending;
    private CancellationToken cancellation;
    public bool PreferCode { get; set; }
    public event Action<GuardChallenge?>? Changed;

    public void Begin(CancellationToken token) { cancellation = token; Cancel(); }
    public void Submit(string code)
    {
        lock (sync) pending?.TrySetResult(code.Trim());
    }
    public void Cancel()
    {
        lock (sync) { pending?.TrySetCanceled(); pending = null; }
        Changed?.Invoke(null);
    }
    private async Task<string> RequestAsync(GuardChallenge challenge)
    {
        TaskCompletionSource<string> completion;
        lock (sync) pending = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Changed?.Invoke(challenge);
        try { return await completion.Task.WaitAsync(cancellation); }
        finally
        {
            lock (sync) if (pending == completion) pending = null;
            Changed?.Invoke(null);
        }
    }
    public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect) => RequestAsync(
        new(GuardPrompt.DeviceCode, PreviousCodeWrong: previousCodeWasIncorrect));
    public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) => RequestAsync(
        new(GuardPrompt.EmailCode, email, previousCodeWasIncorrect));
    public Task<bool> AcceptDeviceConfirmationAsync()
    {
        if (PreferCode) return Task.FromResult(false);
        Changed?.Invoke(new GuardChallenge(GuardPrompt.ApproveOnPhone));
        return Task.FromResult(true);
    }
}
