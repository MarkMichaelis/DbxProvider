using System.IO;

namespace IntelliTect.Dropbox
{
    /// <summary>
    /// Nothing exists at a Dropbox path. Thrown by implementations of
    /// <see cref="DropboxServiceClient"/> that are not backed by the Dropbox API (such
    /// as an in-memory double), so <see cref="DropboxServiceClient.IsPathNotFound"/>
    /// can recognize absence without treating every <see cref="FileNotFoundException"/>
    /// -- a missing assembly or local file, for example -- as "not in Dropbox".
    /// It derives from <see cref="FileNotFoundException"/> so existing callers that
    /// catch that type keep working.
    /// </summary>
    public sealed class DropboxPathNotFoundException : FileNotFoundException
    {
        /// <summary>Creates the exception for <paramref name="path"/>.</summary>
        public DropboxPathNotFoundException(string path)
            : base("Not found: " + path, path)
        {
        }
    }
}
