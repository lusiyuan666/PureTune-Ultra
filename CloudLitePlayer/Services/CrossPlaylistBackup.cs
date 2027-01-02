using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Only the application can supply this scope. The JSON never supplies an account,
// a file name or a list of permissions. Capture it before leaving the UI thread.
internal sealed class PlaylistBackupScope
{
    private readonly Dictionary<MusicSource, string> _accounts;
    private readonly Dictionary<string, (PlaylistOwner Owner, string Name)> _known = new(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, (PlaylistOwner Owner, string Name)> Known => _known;

    internal PlaylistBackupScope(IReadOnlyDictionary<MusicSource, string> accounts,
        IReadOnlyDictionary<PlaylistOwner, string> owned)
    {
        _accounts = accounts.Where(x => (x.Key is MusicSource.QQ or MusicSource.Netease) &&
            !string.IsNullOrWhiteSpace(x.Value)).ToDictionary();
        foreach (var (owner, name) in owned)
            if (_accounts.GetValueOrDefault(owner.Platform) == owner.User && owner.Playlist is not (0 or long.MinValue) &&
                (owner.Platform == MusicSource.QQ) == (owner.Playlist < 0))
                _known.Add(Path.GetFileNameWithoutExtension(owner.Filename), (owner, name));
    }

    // Include signed-in accounts' saved lists even before opening their sidebar.
    // For pre-snapshot arrays (no ID) only an exact known owner can resolve the key.
    internal PlaylistOwner? ResolveExport(string key, long playlist)
    {
        if (Known.TryGetValue(key, out var match)) return match.Owner;
        if (playlist is 0 or long.MinValue) return null;
        var platform = playlist < 0 ? MusicSource.QQ : MusicSource.Netease;
        if (!_accounts.TryGetValue(platform, out var account)) return null;
        var candidate = new PlaylistOwner(platform, account, playlist);
        return candidate.Filename == key + ".json" ? candidate : null;
    }
}

internal sealed partial class CrossPlaylistStore
{
    private const string BackupFormat = "PureTune.CrossPlatform";
    private const int MaxBytes = 16 * 1024 * 1024, MaxLists = 1000, MaxItems = 100_000;
    // Never silently discard fields introduced by a newer player on merge.
    private static readonly JsonSerializerOptions ExistingJson = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static readonly JsonSerializerOptions BackupJson = new()
    {
        MaxDepth = 10,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
    };

    // Keep the v1 wire format. Deliberately no SavedTrackSnapshot deserialization
    // from user-selected JSON (may contain local paths, artwork URLs, etc.).
    private sealed record Document(string Format, int Version, DateTimeOffset ExportedAt,
        int SongCount, List<BackupList> Playlists);
    private sealed record BackupList(string Key, string Platform, string? PlaylistName, string? PlaylistId,
        string[] LocalOrder, BackupRow[] Tracks);
    private sealed record BackupRow(int Order, string Source, string Id, string ExternalId,
        string Name, string Artists, string Album, long DurationMs, string ExternalAlbumId,
        string? Previous, string? Next);

    internal sealed record ExportReport(int Lists, int Songs, int Ordered);
    internal sealed record ListPreview(PlaylistOwner Owner, string Name, int Added, int Duplicates,
        bool RestoreOrder, bool KeepOrder, int LocalFiles)
    {
        public bool Changed => Added > 0 || RestoreOrder;
    }
    internal sealed record ImportPreview(IReadOnlyList<ListPreview> Lists, int Unmatched)
    {
        public int Changes => Lists.Count(l => l.Changed);
        public int Songs => Lists.Sum(l => l.Added);
        public int Orders => Lists.Count(l => l.RestoreOrder);
        public int Conflicts => Lists.Count(l => l.KeepOrder);
        public int SkippedFiles => Lists.Sum(l => l.LocalFiles);
        public int Duplicates => Lists.Sum(l => l.Duplicates);
    }
    internal sealed record ImportResult(ImportPreview Preview, bool Applied);
    private sealed record Change(PlaylistOwner Owner, byte[]? Before, Snapshot After);

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static long Id(string? text, MusicSource source)
    {
        if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long n) ||
            n is 0 or long.MinValue || text != Number(n) ||
            (source != MusicSource.Local && (n < 0) != (source == MusicSource.QQ)))
            throw new InvalidDataException("歌曲、歌单或锚点编号无效");
        return n;
    }

    private static MusicSource Source(string text) => text switch
    {
        "QQ" => MusicSource.QQ,
        "Netease" => MusicSource.Netease,
        "Local" => MusicSource.Local,
        _ => throw new InvalidDataException("未知音乐平台")
    };

    private static bool BadText(string? s) => s == null || s.Length > 2048 ||
        s.Any(ch => char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'));

    private static bool BadToken(string? s) => s == null || s.Length > 128 ||
        s.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'));

    private static void Validate(Document doc)
    {
        if (doc.Format != BackupFormat || doc.Version != 1 || doc.ExportedAt == default ||
            doc.Playlists == null || doc.Playlists.Count > MaxLists)
            throw new InvalidDataException("不支持的备份格式或版本");
        HashSet<string> keys = new(StringComparer.Ordinal);
        int songs = 0, items = 0;
        foreach (var list in doc.Playlists)
        {
            if (list == null || list.Key is not { Length: 64 } || !list.Key.All(Uri.IsHexDigit) ||
                list.Key != list.Key.ToUpperInvariant() || !keys.Add(list.Key) ||
                list.PlaylistName != null && BadText(list.PlaylistName) || list.Tracks == null || list.LocalOrder == null)
                throw new InvalidDataException("歌单字段无效或存在重复歌单");
            var target = Source(list.Platform);
            if (target == MusicSource.Local) throw new InvalidDataException("目标平台无效");
            if (list.PlaylistId != null) Id(list.PlaylistId, target);
            songs += list.Tracks.Length;
            items += list.Tracks.Length + list.LocalOrder.Length;
            if (items > MaxItems || list.LocalOrder.Select(x => Id(x, target)).Distinct().Count() != list.LocalOrder.Length)
                throw new InvalidDataException("备份条目过多或本机排序重复");
            HashSet<(MusicSource, long)> seen = [];
            int index = 0;
            foreach (var row in list.Tracks)
            {
                if (row == null || row.Order != ++index || row.DurationMs is < 0 or > 604800000 ||
                    BadText(row.Name) || BadText(row.Artists) || BadText(row.Album) ||
                    BadToken(row.ExternalId) || BadToken(row.ExternalAlbumId))
                    throw new InvalidDataException("曲目信息或顺序无效");
                var source = Source(row.Source);
                if (source == target || !seen.Add((source, Id(row.Id, source))) ||
                    source == MusicSource.QQ && row.ExternalId.Length == 0)
                    throw new InvalidDataException("曲目来源无效或存在重复曲目");
                if (row.Previous != null) Id(row.Previous, target);
                if (row.Next != null) Id(row.Next, target);
                if (row.Next != null && row.Next == row.Previous) throw new InvalidDataException("锚点无效");
            }
        }
        if (songs != doc.SongCount) throw new InvalidDataException("歌曲数量与备份不符");
    }

    private static BackupRow Project(ImportedTrack track, int index)
    {
        var song = track.Song;
        return new(index + 1, song.Source.ToString(), Number(song.Id),
            song.Source == MusicSource.Local ? "" : song.ExternalId, song.Name, song.Artists, song.Album,
            song.DurationMs, song.Source == MusicSource.Local ? "" : song.ExternalAlbumId,
            track.Previous is long left ? Number(left) : null, track.Next is long right ? Number(right) : null);
    }

    private static void CheckSession(Func<bool> current)
    {
        if (!current()) throw new OperationCanceledException("账号或歌单已变化，请重新选择备份");
    }

    internal Task<ExportReport> ExportAsync(string destination, PlaylistBackupScope scope,
        Func<bool> current, bool overwriteConfirmed = false) => Task.Run(async () =>
    {
        string output = Path.GetFullPath(destination);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (output.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择跨平台曲库以外的备份位置");
        var prior = overwriteConfirmed ? Fingerprint(output) : null;
        List<BackupList> lists = [];
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            CheckSession(current);
            if (!Directory.Exists(directory)) return new ExportReport(0, 0, 0);
            foreach (string path in Directory.EnumerateFiles(directory, "*.json").Order())
            {
                string key = Path.GetFileNameWithoutExtension(path).ToUpperInvariant();
                if (key.Length != 64 || !key.All(Uri.IsHexDigit)) continue;
                // Unknown hashes can belong to unopened lists. Resolve ownership before decoding rows.
                byte[]? candidate = null;
                if (!scope.Known.ContainsKey(key))
                {
                    try
                    {
                        candidate = File.ReadAllBytes(path);
                        using var metadata = JsonDocument.Parse(candidate,
                            new JsonDocumentOptions { AllowDuplicateProperties = false });
                        var rootElement = metadata.RootElement;
                        if (rootElement.ValueKind != JsonValueKind.Object ||
                            !rootElement.TryGetProperty(nameof(Snapshot.PlaylistId), out var id) ||
                            id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var playlist) ||
                            scope.ResolveExport(key, playlist) == null) continue;
                    }
                    catch (JsonException) { continue; }
                }
                var snapshot = candidate == null ? ReadFile(path) : ParseSnapshot(candidate);
                if (snapshot.Rows.Length == 0 && snapshot.NativeOrder.Length == 0) continue;
                if (scope.ResolveExport(key, snapshot.PlaylistId) is not { } owner) continue;
                ValidateSnapshot(owner, snapshot);
                var name = scope.Known.TryGetValue(key, out var info) ? info.Name : snapshot.Name;
                lists.Add(new(key, owner.Platform.ToString(), name, Number(owner.Playlist),
                    snapshot.NativeOrder.Select(Number).ToArray(), snapshot.Rows.Select(Project).ToArray()));
            }
        }
        finally { _gate.Release(); }
        if (lists.Count == 0) return new ExportReport(0, 0, 0);
        var doc = new Document(BackupFormat, 1, DateTimeOffset.UtcNow, lists.Sum(l => l.Tracks.Length), lists);
        Validate(doc);
        string temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, doc, BackupJson);
                if (stream.Length > MaxBytes) throw new InvalidDataException("备份文件超过 16 MB");
                stream.Flush(true);
            }
            CheckSession(current);
            if (prior != null && !prior.AsSpan().SequenceEqual(Fingerprint(output)))
                throw new InvalidOperationException("备份目标已变化，请重新确认保存位置");
            File.Move(temp, output, overwrite: prior != null);
        }
        finally { File.Delete(temp); }
        return new ExportReport(lists.Count, doc.SongCount, lists.Count(l => l.LocalOrder.Length != 0));
    });

    private static byte[] ReadBackup(string file)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        long size = input.Length;
        if (size is <= 0 or > MaxBytes) throw new InvalidDataException("空文件或备份超过 16 MB");
        var bytes = new byte[(int)size];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static ParsedBackup ParseBackup(byte[] bytes)
    {
        ReadOnlySpan<byte> data = bytes;
        if (data.StartsWith(Encoding.UTF8.Preamble)) data = data[3..];
        var doc = JsonSerializer.Deserialize<Document>(data, BackupJson) ?? throw new InvalidDataException();
        Validate(doc);
        return new(doc, SHA256.HashData(bytes));
    }

    private sealed record ParsedBackup(Document Document, byte[] Digest);

    private static ImportedTrack RestoreTrack(BackupRow row, MusicSource target)
    {
        var source = Source(row.Source);
        if (source == MusicSource.Local) throw new InvalidDataException();
        var song = new SavedTrackSnapshot
        {
            Source = source,
            Id = Id(row.Id, source),
            ExternalId = row.ExternalId,
            Name = row.Name,
            Artists = row.Artists,
            Album = row.Album,
            DurationMs = row.DurationMs,
            ExternalAlbumId = row.ExternalAlbumId,
            IsImported = true
        };
        return new(song, row.Previous == null ? null : Id(row.Previous, target),
            row.Next == null ? null : Id(row.Next, target));
    }

    private static ListPreview MergeList(PlaylistOwner owner, string name, BackupList list, Snapshot existing,
        out Snapshot next)
    {
        if (list.Platform != owner.Platform.ToString() ||
            list.PlaylistId != null && Id(list.PlaylistId, owner.Platform) != owner.Playlist)
            throw new InvalidDataException("目标歌单与备份标识不匹配");
        var seen = existing.Rows.Select(r => (r.Song.Source, r.Song.Id)).ToHashSet();
        var mids = existing.Rows.Where(r => r.Song.Source == MusicSource.QQ)
            .Select(r => r.Song.ExternalId).ToHashSet(StringComparer.Ordinal);
        List<ImportedTrack> rows = [.. existing.Rows];
        int skipped = 0;
        foreach (var row in list.Tracks)
        {
            // Local entries in newer backups are informational. Never infer a
            // file path from an ID, title, external identifier or album field.
            if (row.Source == "Local") { skipped++; continue; }
            var track = RestoreTrack(row, owner.Platform);
            var song = track.Song;
            if (!seen.Add((song.Source, song.Id)) || song.Source == MusicSource.QQ && !mids.Add(song.ExternalId))
                continue;
            rows.Add(track);
        }
        long[] order = list.LocalOrder.Select(x => Id(x, owner.Platform)).ToArray();
        bool restore = existing.NativeOrder.Length == 0 && order.Length > 0;
        bool conflict = !restore && order.Length > 0 && !existing.NativeOrder.SequenceEqual(order);
        next = new(rows.ToArray(), restore ? order : existing.NativeOrder,
            owner.Playlist, existing.Name ?? name, owner.Platform);
        ValidateSnapshot(owner, next);
        int added = rows.Count - existing.Rows.Length;
        return new(owner, name, added, list.Tracks.Length - skipped - added, restore, conflict, skipped);
    }

    private string PathFor(PlaylistOwner owner) => Path.Combine(directory, owner.Filename);

    private static byte[]? Fingerprint(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return SHA256.HashData(stream);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private void RequireUnchanged(Change change)
    {
        var actual = Fingerprint(PathFor(change.Owner));
        if (!(actual == null ? change.Before == null :
            change.Before != null && actual.AsSpan().SequenceEqual(change.Before)))
        {
            _loaded.Remove(change.Owner);
            throw new InvalidOperationException("预览后歌单已修改，请重新导入");
        }
    }

    // Keep the parsed changes private. The UI can approve the exact preview or
    // cancel it, but cannot redirect a change or pass a path from the document.
    internal async Task<ImportResult> ImportAsync(string source, PlaylistBackupScope scope, Func<bool> current,
        Func<ImportPreview, Task<bool>> confirm)
    {
        string input = Path.GetFullPath(source);
        List<Change> changes = [];
        var (preview, digest) = await Task.Run(async () =>
        {
            CheckSession(current);
            var parsed = ParseBackup(ReadBackup(input));
            List<ListPreview> reviews = [];
            int unmatched = 0;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var list in parsed.Document.Playlists)
                {
                    // Resolve only by trusted, currently owned key, never by name
                    // or by interpreting backup Key as a relative storage path.
                    if (!scope.Known.TryGetValue(list.Key, out var match)) { unmatched++; continue; }
                    var owner = match.Owner;
                    var file = PathFor(owner);
                    byte[]? data;
                    try { data = File.ReadAllBytes(file); }
                    catch (FileNotFoundException) { data = null; }
                    catch (DirectoryNotFoundException) { data = null; }
                    byte[]? before = data == null ? null : SHA256.HashData(data);
                    var existing = data == null ? new Snapshot([], []) : ParseSnapshot(data, ExistingJson);
                    ValidateSnapshot(owner, existing);
                    var review = MergeList(owner, match.Name, list, existing, out var next);
                    reviews.Add(review);
                    if (review.Changed) changes.Add(new(owner, before, next));
                }
            }
            finally { _gate.Release(); }
            return (new ImportPreview(reviews.AsReadOnly(), unmatched), parsed.Digest);
        });

        // No lock or file handle is held while the user considers the preview.
        CheckSession(current);
        if (changes.Count == 0 || !await confirm(preview)) return new(preview, false);
        CheckSession(current);
        await Task.Run(async () =>
        {
            if (!SHA256.HashData(ReadBackup(input)).AsSpan().SequenceEqual(digest))
                throw new InvalidOperationException("预览后备份文件已变化，请重新导入");
            await _gate.WaitAsync().ConfigureAwait(false);
            try { Commit(changes, current); }
            finally { _gate.Release(); }
        });
        return new(preview, true);
    }

    internal sealed class RecoveryException(string path) : IOException("回滚未完成，已保留恢复副本")
    {
        internal string RecoveryDirectory { get; } = path;
    }

    // Stage beside the target on the same volume. Keep rollback copies until all replacements finish.

    private void Commit(List<Change> changes, Func<bool> current)
    {
        CheckSession(current);
        foreach (var change in changes) RequireUnchanged(change);
        Directory.CreateDirectory(directory);
        string transaction = Path.Combine(directory, ".restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(transaction);
        string Staged(Change c) => Path.Combine(transaction, c.Owner.Filename);
        int applied = 0;
        bool keepRecovery = false;
        try
        {
            foreach (var change in changes) WriteSnapshot(Staged(change), change.After);
            foreach (var change in changes)
            {
                RequireUnchanged(change);
                CheckSession(current);
                string staged = Staged(change), file = PathFor(change.Owner);
                if (change.Before == null) File.Move(staged, file);
                else File.Replace(staged, file, staged + ".previous");
                applied++;
            }
            CheckSession(current);
            foreach (var change in changes) _loaded[change.Owner] = change.After;
        }
        catch
        {
            for (int i = applied - 1; i >= 0; i--)
            {
                var change = changes[i];
                _loaded.Remove(change.Owner);
                try
                {
                    if (change.Before == null) File.Delete(PathFor(change.Owner));
                    else File.Move(Staged(change) + ".previous", PathFor(change.Owner), overwrite: true);
                }
                catch (IOException) { keepRecovery = true; }
                catch (UnauthorizedAccessException) { keepRecovery = true; }
            }
            if (keepRecovery)
                throw new RecoveryException(transaction);
            throw;
        }
        finally
        {
            if (!keepRecovery)
            {
                try { Directory.Delete(transaction, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
