using Android.App;
using Android.Content;
using Android.Provider;
using Steamphone.Core;
using Steamphone.Services;
using Uri = Android.Net.Uri;

namespace Steamphone.Platforms.Android;

public sealed class AndroidBackupDocuments : IBackupDocuments
{
    private static MainActivity Activity => Platform.CurrentActivity as MainActivity
        ?? throw new AppException(AppError.FileNeedsOpenApp);
    // The activity that opened the picker may be gone when the result arrives.
    private static ContentResolver Resolver => global::Android.App.Application.Context.ContentResolver!;

    public async Task<string?> SaveAsync(string suggestedName, byte[] contents)
    {
        using var intent = new Intent(Intent.ActionCreateDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("application/json");
        intent.PutExtra(Intent.ExtraTitle, suggestedName);
        intent.PutExtra(DocumentsContract.ExtraInitialUri,
            DocumentsContract.BuildDocumentUri("com.android.externalstorage.documents", "primary:Download"));
        var uri = await Activity.ChooseBackupDocumentAsync(intent);
        if (uri is null) return null;
        // The user can pick an existing file, and "w" alone may leave the end of a longer one in place.
        // If opening fails, that file still has its old content, so only a failed write deletes it.
        await using (var stream = Resolver.OpenOutputStream(uri, "wt") ?? throw new AppException(AppError.FileNotWritable))
        {
            try
            {
                await stream.WriteAsync(contents);
                await stream.FlushAsync();
            }
            catch
            {
                try { DocumentsContract.DeleteDocument(Resolver, uri); }
                catch (Exception) { /* A document provider may not support deletion after a failed write. */ }
                throw;
            }
        }
        return GetName(uri) ?? suggestedName;
    }

    public async Task<BackupDocument?> OpenAsync()
    {
        using var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        // Some document providers incorrectly classify JSON as text/plain or octet-stream.
        // The codec validates the content rather than trusting its MIME type or extension.
        intent.SetType("*/*");
        var uri = await Activity.ChooseBackupDocumentAsync(intent);
        if (uri is null) return null;
        var stream = Resolver.OpenInputStream(uri)
            ?? throw new AppException(AppError.FileNotReadable);
        return new BackupDocument(GetName(uri) ?? "backup.json", stream);
    }

    private static string? GetName(Uri uri)
    {
        using var cursor = Resolver.Query(uri, [IOpenableColumns.DisplayName!], null, null, null);
        return cursor?.MoveToFirst() == true ? cursor.GetString(0) : null;
    }
}
