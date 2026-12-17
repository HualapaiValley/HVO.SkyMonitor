using System.Text;
using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Configuration;

internal static class OidcSecretFile
{
    private const string InvalidFile = "Oidc:ClientSecretFile must be an absolute path to a readable, non-empty regular file without symbolic links.";
    private const int MaximumBytes = 4096;

    internal static string Read(string path)
    {
        try
        {
            using var stream = SecureFileSystem.OpenPinnedNonEmptyRegularFileReadOnly(path, MaximumBytes);
            var bytes = new byte[MaximumBytes + 1];
            var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length > MaximumBytes)
                throw new IOException();

            var secret = new UTF8Encoding(false, true).GetString(bytes, 0, length).Trim();
            return secret.Length > 0 ? secret : throw new IOException();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or EntryPointNotFoundException or DllNotFoundException)
        {
            throw new InvalidOperationException(InvalidFile);
        }
    }
}
