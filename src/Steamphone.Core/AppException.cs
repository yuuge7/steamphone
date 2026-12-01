namespace Steamphone.Core;

public enum AppError
{
    SelectApp, InvalidAppId, MappingExists, MappingAppChanged, InvalidSettings, ActiveSession,
    SessionConflict, TotalTooLarge, BackupTooLarge, BackupEmpty, BackupInvalid, BackupVersion, BackupSettings,
    BackupTooManyRows, BackupMapping, BackupDuplicateMappings, BackupSession, BackupGame,
    CredentialsRequired, LocalOnly, ConnectionClosed, SessionUnavailable, LibraryUnavailable,
    ServiceNotStarted, ServiceStillStopping, FileNeedsOpenApp, FilePickerOpen, FileNotWritable, FileNotReadable
}

/// <summary>An expected failure. It carries a code, and the interface supplies the translated text.</summary>
public sealed class AppException(AppError error, Exception? inner = null) : Exception(error.ToString(), inner)
{
    public AppError Error { get; } = error;
}
