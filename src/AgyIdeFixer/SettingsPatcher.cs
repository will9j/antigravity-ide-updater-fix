using System.Text;
using System.Text.Json;

namespace AgyIdeFixer;

public static class SettingsPatcher
{
    public const string SettingKey = "update.enableWindowsBackgroundUpdates";
    private const string BackupSuffix = ".agy-fixer.bak";
    private const string LatestBackupSuffix = ".agy-fixer.latest.bak";
    private const string StateSuffix = ".agy-fixer.state.json";
    private sealed record ChangeState(bool FileExisted, string? OriginalValue);

    private static readonly JsonDocumentOptions JsoncOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static (SettingsProtectionState State, bool? CurrentValue, string? Error) Inspect(string settingsPath)
    {
        try
        {
            var content = File.ReadAllText(settingsPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(content))
            {
                return (SettingsProtectionState.Unprotected, null, null);
            }

            using var doc = JsonDocument.Parse(content, JsoncOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (SettingsProtectionState.InvalidJson, null, "settings.json root is not a JSON object.");
            }

            if (doc.RootElement.EnumerateObject().Count(p => p.Name == SettingKey) > 1)
                return (SettingsProtectionState.InvalidJson, null, "Duplicate update setting keys found.");

            if (doc.RootElement.TryGetProperty(SettingKey, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.False)
                {
                    return (SettingsProtectionState.ProtectedFalse, false, null);
                }

                if (prop.ValueKind == JsonValueKind.True)
                {
                    return (SettingsProtectionState.Unprotected, true, null);
                }

                return (SettingsProtectionState.Unprotected, null, $"Setting value type is {prop.ValueKind}.");
            }

            return (SettingsProtectionState.Unprotected, null, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (SettingsProtectionState.MissingFile, null, null);
        }
        catch (UnauthorizedAccessException ex)
        {
            return (SettingsProtectionState.AccessDenied, null, $"Permission denied reading settings file: {ex.Message}");
        }
        catch (IOException ex)
        {
            return (SettingsProtectionState.AccessDenied, null, $"Failed to read settings file: {ex.Message}");
        }
        catch (JsonException ex)
        {
            return (SettingsProtectionState.InvalidJson, null, $"Failed to parse settings.json: {ex.Message}");
        }
    }

    public static OperationResult EnsureBackgroundUpdatesDisabled(string settingsPath, bool dryRun, Action<string>? log = null)
    {
        var details = new List<string>();
        try
        {
            var fullPath = Path.GetFullPath(settingsPath);
            PathSafety.NoReparseAncestors(fullPath);
            var parentDir = Path.GetDirectoryName(fullPath);

            string? original;
            try
            {
                original = File.ReadAllText(fullPath, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                original = null;
            }

            if (original is null)
            {
                var freshContent = "{\n    \"update.enableWindowsBackgroundUpdates\": false\n}\n";
                if (dryRun)
                {
                    details.Add($"[Dry-Run] Would create {fullPath} with \"{SettingKey}\": false");
                    return new OperationResult(true, "Dry-run complete: would create settings.json and disable Windows background updates.", details);
                }

                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                CreateBackups(fullPath, "", details, fileExisted: false);
                WriteAtomicUtf8(fullPath, freshContent);
                details.Add($"Created settings file with \"{SettingKey}\": false -> {fullPath}");
                log?.Invoke(details[^1]);
                return new OperationResult(true, "Created settings.json and disabled Windows background updates.", details);
            }

            if (string.IsNullOrWhiteSpace(original))
            {
                var freshContent = "{\n    \"update.enableWindowsBackgroundUpdates\": false\n}\n";
                if (dryRun)
                {
                    details.Add($"[Dry-Run] Would populate empty settings file {fullPath} with \"{SettingKey}\": false");
                    return new OperationResult(true, "Dry-run complete: would update empty settings.json.", details);
                }

                CreateBackups(fullPath, original, details);
                WriteAtomicUtf8(fullPath, freshContent);
                details.Add($"Updated empty settings file with \"{SettingKey}\": false");
                return new OperationResult(true, "Updated settings.json and disabled Windows background updates.", details);
            }

            // Validate original JSONC first
            using (var checkDoc = JsonDocument.Parse(original, JsoncOptions))
            {
                if (checkDoc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return new OperationResult(false, "settings.json root is not a JSON object; cannot patch automatically.", details);
                }

                if (checkDoc.RootElement.EnumerateObject().Count(p => p.Name == SettingKey) > 1)
                    return new OperationResult(false, "Duplicate update setting keys found; resolve duplicates first.", details);

                if (checkDoc.RootElement.TryGetProperty(SettingKey, out var existingVal) &&
                    existingVal.ValueKind == JsonValueKind.False)
                {
                    details.Add($"Settings file already contains \"{SettingKey}\": false; no changes needed.");
                    return new OperationResult(true, "settings.json is already protected.", details);
                }
            }

            var patched = PatchJsoncText(original);

            // Verify patched result parses cleanly and has expected value
            using (var verifyDoc = JsonDocument.Parse(patched, JsoncOptions))
            {
                if (!verifyDoc.RootElement.TryGetProperty(SettingKey, out var prop) ||
                    prop.ValueKind != JsonValueKind.False)
                {
                    return new OperationResult(false, "Patched JSONC verification failed; write aborted to protect existing settings.", details);
                }
            }

            if (dryRun)
            {
                details.Add($"[Dry-Run] Would back up and update {fullPath}, preserving comments and setting \"{SettingKey}\": false");
                return new OperationResult(true, "Dry-run complete: would patch settings.json to disable Windows background updates.", details);
            }

            CreateBackups(fullPath, original, details);
            if (File.ReadAllText(fullPath, Encoding.UTF8) != original)
                return new OperationResult(false, "Settings file changed during patching; write aborted.", details);
            WriteAtomicUtf8(fullPath, patched);
            details.Add($"Preserved existing comments/formatting and wrote \"{SettingKey}\": false");
            log?.Invoke(details[^1]);
            return new OperationResult(true, "Successfully disabled Windows background updates in settings.json.", details);
        }
        catch (Exception ex)
        {
            return new OperationResult(false, $"Failed to update settings.json: {ex.Message}", details);
        }
    }

    public static OperationResult RestoreBackup(string settingsPath, bool dryRun)
    {
        var details = new List<string>();
        try
        {
            var fullPath = Path.GetFullPath(settingsPath);
            PathSafety.NoReparseAncestors(fullPath);
            var statePath = fullPath + StateSuffix;
            var backupPath = fullPath + BackupSuffix;
            if (!File.Exists(backupPath) && !File.Exists(statePath))
            {
                details.Add($"Original backup file not found at {backupPath}; skipping settings restore.");
                return new OperationResult(true, "No settings backup found to restore.", details);
            }

            PathSafety.NoReparseAncestors(statePath);
            PathSafety.NoReparseAncestors(backupPath);
            var state = File.Exists(statePath)
                ? JsonSerializer.Deserialize<ChangeState>(File.ReadAllText(statePath)) ?? throw new JsonException("Invalid settings change state record.")
                : new ChangeState(true, ReadSettingValue(File.ReadAllText(backupPath, Encoding.UTF8)));
            if (!File.Exists(fullPath)) return new(false, "Current settings file was removed; refusing to overwrite user changes.", details);
            var current = File.ReadAllText(fullPath, Encoding.UTF8);
            if (ReadSettingValue(current) != "false")
                return new(false, "Update setting was modified by the user; conflict detected, restore aborted.", details);
            var restored = state.OriginalValue is null ? RemoveSetting(current) : PatchJsoncText(current, state.OriginalValue);
            using var verified = JsonDocument.Parse(restored, JsoncOptions);
            if (ReadSettingValue(restored) != state.OriginalValue) throw new JsonException("Restored settings verification failed.");
            if (dryRun) return new(true, "[Dry-Run] Would restore only the update setting changed by this tool, preserving other preferences.", details);
            if (File.ReadAllText(fullPath, Encoding.UTF8) != current) return new(false, "Settings file changed during restore; write aborted.", details);
            // Even a newly created file may now contain comments or new preferences; keep it.
            WriteAtomicUtf8(fullPath, restored);
            if (File.Exists(statePath)) File.Delete(statePath);
            details.Add("Other settings and comments preserved; original backup retained.");
            return new(true, "Restored the update setting modified by this tool.", details);
        }
        catch (Exception ex)
        {
            return new OperationResult(false, $"Failed to restore settings.json: {ex.Message}", details);
        }
    }

    internal static string PatchJsoncText(string text, string value = "false")
    {
        var tokens = TokenizeJsonc(text);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        var depth = 0;
        var rootOpenIndex = -1;
        var rootCloseIndex = -1;
        var lastTokenBeforeRootClose = -1;
        string? detectedIndent = null;

        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Kind == TokenKind.OpenBrace)
            {
                depth++;
                if (depth == 1 && rootOpenIndex == -1)
                {
                    rootOpenIndex = i;
                }
            }
            else if (tok.Kind == TokenKind.CloseBrace)
            {
                if (depth == 1)
                {
                    rootCloseIndex = i;
                    break;
                }
                depth--;
            }
            else if (tok.Kind == TokenKind.OpenBracket)
            {
                depth++;
            }
            else if (tok.Kind == TokenKind.CloseBracket)
            {
                depth--;
            }

            if (depth == 1 && rootOpenIndex != -1 && i > rootOpenIndex)
            {
                lastTokenBeforeRootClose = i;
            }

            // Detect top-level property key at object depth == 1
            if (depth == 1 && tok.Kind == TokenKind.String)
            {
                // Check if next token is ':'
                if (i + 1 < tokens.Count && tokens[i + 1].Kind == TokenKind.Colon)
                {
                    detectedIndent ??= DetectLineIndent(text, tok.Start);

                    var keyName = UnescapeJsonString(text[tok.Start..tok.End]);
                    if (string.Equals(keyName, SettingKey, StringComparison.Ordinal))
                    {
                        var valStartIdx = i + 2;
                        if (valStartIdx < tokens.Count)
                        {
                            var valEndIdx = FindValueEndTokenIndex(tokens, valStartIdx);
                            var spanStart = tokens[valStartIdx].Start;
                            var spanEnd = tokens[valEndIdx].End;
                            return string.Concat(text.AsSpan(0, spanStart), value, text.AsSpan(spanEnd));
                        }
                    }
                }
            }
        }

        if (rootOpenIndex == -1 || rootCloseIndex == -1)
        {
            throw new JsonException("Valid JSON root object structure not found.");
        }

        var indent = detectedIndent ?? "    ";
        var closeBracePos = tokens[rootCloseIndex].Start;

        if (lastTokenBeforeRootClose == -1)
        {
            // Empty root object {}
            var insertBlock = $"{newline}{indent}\"{SettingKey}\": {value}{newline}";
            return string.Concat(text.AsSpan(0, closeBracePos), insertBlock, text.AsSpan(closeBracePos));
        }

        var lastTok = tokens[lastTokenBeforeRootClose];
        var needsComma = lastTok.Kind != TokenKind.Comma;

        // Check if there is already a newline before closeBracePos (ignoring spaces/tabs on closeBrace line)
        var lineStartOfClose = closeBracePos;
        while (lineStartOfClose > 0 && (text[lineStartOfClose - 1] == ' ' || text[lineStartOfClose - 1] == '\t'))
        {
            lineStartOfClose--;
        }
        var hasNewlineBeforeCloseLine = lineStartOfClose > 0 && (text[lineStartOfClose - 1] == '\n' || text[lineStartOfClose - 1] == '\r');

        var sb = new StringBuilder(text.Length + 80);
        if (needsComma)
        {
            sb.Append(text.AsSpan(0, lastTok.End));
            sb.Append(',');
            sb.Append(text.AsSpan(lastTok.End, lineStartOfClose - lastTok.End));
        }
        else
        {
            sb.Append(text.AsSpan(0, lineStartOfClose));
        }

        if (!hasNewlineBeforeCloseLine)
        {
            sb.Append(newline);
        }

        sb.Append(indent);
        sb.Append($"\"{SettingKey}\": {value}");
        sb.Append(newline);
        sb.Append(text.AsSpan(lineStartOfClose));

        return sb.ToString();
    }

    private static int FindValueEndTokenIndex(List<JsonToken> tokens, int startIndex)
    {
        var first = tokens[startIndex];
        if (first.Kind is not (TokenKind.OpenBrace or TokenKind.OpenBracket))
        {
            return startIndex;
        }

        var depth = 0;
        for (var i = startIndex; i < tokens.Count; i++)
        {
            if (tokens[i].Kind is TokenKind.OpenBrace or TokenKind.OpenBracket)
            {
                depth++;
            }
            else if (tokens[i].Kind is TokenKind.CloseBrace or TokenKind.CloseBracket)
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return tokens.Count - 1;
    }

    private static string DetectLineIndent(string text, int pos)
    {
        var lineStart = pos;
        while (lineStart > 0 && text[lineStart - 1] != '\n' && text[lineStart - 1] != '\r')
        {
            lineStart--;
        }

        var indentEnd = lineStart;
        while (indentEnd < pos && (text[indentEnd] == ' ' || text[indentEnd] == '\t'))
        {
            indentEnd++;
        }

        var indent = text[lineStart..indentEnd];
        return indent.Length > 0 ? indent : "    ";
    }

    private static string UnescapeJsonString(string quoted)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(quoted) ?? string.Empty;
        }
        catch
        {
            return quoted.Trim('"');
        }
    }

    private static string? ReadSettingValue(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        using var doc = JsonDocument.Parse(text, JsoncOptions);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Settings file root is not a JSON object.");
        if (doc.RootElement.EnumerateObject().Count(p => p.Name == SettingKey) > 1) throw new JsonException("Duplicate update setting keys found.");
        return doc.RootElement.TryGetProperty(SettingKey, out var value) ? value.GetRawText() : null;
    }

    private static string RemoveSetting(string text)
    {
        var tokens = TokenizeJsonc(text);
        var depth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind is TokenKind.OpenBrace or TokenKind.OpenBracket) depth++;
            else if (token.Kind is TokenKind.CloseBrace or TokenKind.CloseBracket) depth--;
            if (depth != 1 || token.Kind != TokenKind.String || i + 2 >= tokens.Count || tokens[i + 1].Kind != TokenKind.Colon || UnescapeJsonString(text[token.Start..token.End]) != SettingKey) continue;
            var endIndex = FindValueEndTokenIndex(tokens, i + 2);
            var start = token.Start;
            var end = tokens[endIndex].End;
            if (endIndex + 1 < tokens.Count && tokens[endIndex + 1].Kind == TokenKind.Comma) end = tokens[endIndex + 1].End;
            else if (i > 0 && tokens[i - 1].Kind == TokenKind.Comma) start = tokens[i - 1].Start;
            return text.Remove(start, end - start);
        }
        throw new JsonException("Update setting key to remove was not found.");
    }

    private static void CreateBackups(string fullPath, string originalContent, List<string> details, bool fileExisted = true)
    {
        var initialBackup = fullPath + BackupSuffix;
        if (!File.Exists(initialBackup))
        {
            WriteAtomicUtf8(initialBackup, originalContent);
            details.Add($"Created initial settings backup: {initialBackup}");
        }

        var latestBackup = fullPath + LatestBackupSuffix;
        WriteAtomicUtf8(latestBackup, originalContent);
        var statePath = fullPath + StateSuffix;
        if (!File.Exists(statePath)) WriteAtomicUtf8(statePath, JsonSerializer.Serialize(new ChangeState(fileExisted, ReadSettingValue(originalContent))));
    }

    private static void WriteAtomicUtf8(string targetPath, string content)
    {
        PathSafety.NoReparseAncestors(targetPath);
        var tmpPath = targetPath + $".tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        File.WriteAllText(tmpPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmpPath, targetPath, overwrite: true);
    }

    private enum TokenKind
    {
        OpenBrace,
        CloseBrace,
        OpenBracket,
        CloseBracket,
        Colon,
        Comma,
        String,
        Literal
    }

    private readonly record struct JsonToken(TokenKind Kind, int Start, int End);

    private static List<JsonToken> TokenizeJsonc(string text)
    {
        var tokens = new List<JsonToken>();
        var i = 0;
        var len = text.Length;

        while (i < len)
        {
            var c = text[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Line comment //
            if (c == '/' && i + 1 < len && text[i + 1] == '/')
            {
                i += 2;
                while (i < len && text[i] != '\n')
                {
                    i++;
                }
                continue;
            }

            // Block comment /* ... */
            if (c == '/' && i + 1 < len && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(text[i] == '*' && text[i + 1] == '/'))
                {
                    i++;
                }
                i = Math.Min(len, i + 2);
                continue;
            }

            switch (c)
            {
                case '{':
                    tokens.Add(new JsonToken(TokenKind.OpenBrace, i, i + 1));
                    i++;
                    break;
                case '}':
                    tokens.Add(new JsonToken(TokenKind.CloseBrace, i, i + 1));
                    i++;
                    break;
                case '[':
                    tokens.Add(new JsonToken(TokenKind.OpenBracket, i, i + 1));
                    i++;
                    break;
                case ']':
                    tokens.Add(new JsonToken(TokenKind.CloseBracket, i, i + 1));
                    i++;
                    break;
                case ':':
                    tokens.Add(new JsonToken(TokenKind.Colon, i, i + 1));
                    i++;
                    break;
                case ',':
                    tokens.Add(new JsonToken(TokenKind.Comma, i, i + 1));
                    i++;
                    break;
                case '"':
                    var strStart = i;
                    i++;
                    while (i < len)
                    {
                        if (text[i] == '\\')
                        {
                            i += 2;
                            continue;
                        }
                        if (text[i] == '"')
                        {
                            i++;
                            break;
                        }
                        i++;
                    }
                    tokens.Add(new JsonToken(TokenKind.String, strStart, Math.Min(len, i)));
                    break;
                default:
                    var litStart = i;
                    while (i < len &&
                           !char.IsWhiteSpace(text[i]) &&
                           text[i] is not ('{' or '}' or '[' or ']' or ':' or ',' or '"' or '/'))
                    {
                        i++;
                    }
                    tokens.Add(new JsonToken(TokenKind.Literal, litStart, i));
                    break;
            }
        }

        return tokens;
    }
}
