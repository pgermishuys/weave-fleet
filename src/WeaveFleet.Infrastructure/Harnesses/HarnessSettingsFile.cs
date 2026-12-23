using System.Text.Json;

namespace WeaveFleet.Infrastructure.Harnesses;

/// <summary>Reads a harness's own JSON settings file, which may have comments and trailing commas.</summary>
internal static class HarnessSettingsFile
{
    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>
    /// The settings at <paramref name="path"/>, a JSON object, or <see langword="null"/> when there's no file. False when
    /// the file is there but can't be read, so a caller doesn't take "can't tell" for "nothing set".
    /// </summary>
    public static bool TryRead(string path, out JsonDocument? settings)
    {
        settings = null;
        try
        {
            var document = JsonDocument.Parse(File.ReadAllText(path), Options);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                return false;
            }
            settings = document;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}
