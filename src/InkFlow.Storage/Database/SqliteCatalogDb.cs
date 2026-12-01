using System.Text.Json;
using InkFlow.Core.Models;
using Microsoft.Data.Sqlite;

namespace InkFlow.Storage.Database;

public sealed record SearchHit(
    Guid NoteId,
    Guid? PageId,
    string SourceType,
    string Snippet,
    string? BoundingBoxJson);

public sealed record CatalogNoteSummary(
    Guid Id,
    string FolderPath,
    string Title,
    List<string> Tags,
    int PageCount,
    bool IsFavorite,
    bool IsPdfBacked,
    long EstimatedSizeBytes,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Local SQLite WAL + FTS5 catalog and full-text search index (notes, handwriting, typed text, PDF text).
/// Always rebuildable from Document Bundles if deleted.
/// </summary>
public sealed class SqliteCatalogDb : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _sync = new();
    private bool _disposed;

    public SqliteCatalogDb(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connection = new SqliteConnection(csb.ToString());
        _connection.Open();
        InitializeSchema();
    }

    private void InitializeSchema()
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;

                CREATE TABLE IF NOT EXISTS notes (
                    id TEXT PRIMARY KEY,
                    folder_path TEXT NOT NULL,
                    title TEXT NOT NULL,
                    tags_json TEXT NOT NULL,
                    page_count INTEGER NOT NULL,
                    is_favorite INTEGER NOT NULL DEFAULT 0,
                    is_pdf_backed INTEGER NOT NULL DEFAULT 0,
                    estimated_size_bytes INTEGER NOT NULL DEFAULT 0,
                    updated_at_unix INTEGER NOT NULL
                );

                CREATE VIRTUAL TABLE IF NOT EXISTS fts_content USING fts5(
                    note_id UNINDEXED,
                    page_id UNINDEXED,
                    source_type UNINDEXED,
                    content,
                    bbox_json UNINDEXED
                );

                CREATE TABLE IF NOT EXISTS projects (
                    name TEXT PRIMARY KEY,
                    sort_order INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS folders (
                    project_name TEXT NOT NULL,
                    folder_name TEXT NOT NULL,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (project_name, folder_name)
                );
                """;
            cmd.ExecuteNonQuery();
        }
        EnsureDefaultProjectStructure();
    }

    public static (string Project, string Folder) ParseFolderPath(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return ("Default", "Chung");
        int slash = folderPath.IndexOf('/');
        if (slash < 0)
            return ("Default", folderPath.Trim());
        string proj = folderPath[..slash].Trim();
        string fold = folderPath[(slash + 1)..].Trim();
        return (
            string.IsNullOrEmpty(proj) ? "Default" : proj,
            string.IsNullOrEmpty(fold) ? "Chung" : fold);
    }

    public static string CombineFolderPath(string projectName, string folderName) =>
        $"{projectName.Trim()}/{folderName.Trim()}";

    private void EnsureDefaultProjectStructure()
    {
        lock (_sync)
        {
            if (_disposed) return;
            using var tx = _connection.BeginTransaction();
            using (var countCmd = _connection.CreateCommand())
            {
                countCmd.Transaction = tx;
                countCmd.CommandText = "SELECT COUNT(*) FROM projects;";
                long count = (long)(countCmd.ExecuteScalar() ?? 0L);
                if (count == 0)
                {
                    using var insProj = _connection.CreateCommand();
                    insProj.Transaction = tx;
                    insProj.CommandText = "INSERT OR IGNORE INTO projects (name, sort_order) VALUES ('Default', 0);";
                    insProj.ExecuteNonQuery();

                    using var insFold = _connection.CreateCommand();
                    insFold.Transaction = tx;
                    insFold.CommandText = "INSERT OR IGNORE INTO folders (project_name, folder_name, sort_order) VALUES ('Default', 'Chung', 0);";
                    insFold.ExecuteNonQuery();
                }
            }

            // Sync any existing note folder paths into projects & folders tables
            var existingPaths = new List<string>();
            using (var sel = _connection.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT DISTINCT folder_path FROM notes;";
                using var r = sel.ExecuteReader();
                while (r.Read()) existingPaths.Add(r.GetString(0));
            }
            foreach (var fp in existingPaths)
            {
                var (proj, fold) = ParseFolderPath(fp);
                using var ip = _connection.CreateCommand();
                ip.Transaction = tx;
                ip.CommandText = "INSERT OR IGNORE INTO projects (name, sort_order) VALUES ($p, 1);";
                ip.Parameters.AddWithValue("$p", proj);
                ip.ExecuteNonQuery();

                using var ifld = _connection.CreateCommand();
                ifld.Transaction = tx;
                ifld.CommandText = "INSERT OR IGNORE INTO folders (project_name, folder_name, sort_order) VALUES ($p, $f, 1);";
                ifld.Parameters.AddWithValue("$p", proj);
                ifld.Parameters.AddWithValue("$f", fold);
                ifld.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<string> ListProjects()
    {
        var result = new List<string>();
        lock (_sync)
        {
            if (_disposed) return result;
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT name FROM projects ORDER BY sort_order ASC, name COLLATE NOCASE ASC;";
            using var r = cmd.ExecuteReader();
            while (r.Read()) result.Add(r.GetString(0));
        }
        if (result.Count == 0)
        {
            EnsureDefaultProjectStructure();
            result.Add("Default");
        }
        return result;
    }

    public bool CreateProject(string projectName)
    {
        string clean = projectName.Trim().Replace("/", "-");
        if (string.IsNullOrWhiteSpace(clean)) return false;
        lock (_sync)
        {
            if (_disposed) return false;
            using var tx = _connection.BeginTransaction();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO projects (name, sort_order) VALUES ($name, (SELECT COALESCE(MAX(sort_order), 0) + 1 FROM projects));";
                cmd.Parameters.AddWithValue("$name", clean);
                int rows = cmd.ExecuteNonQuery();
                if (rows == 0)
                {
                    tx.Rollback();
                    return false;
                }
            }
            using (var fcmd = _connection.CreateCommand())
            {
                fcmd.Transaction = tx;
                fcmd.CommandText = "INSERT OR IGNORE INTO folders (project_name, folder_name, sort_order) VALUES ($p, 'Chung', 0);";
                fcmd.Parameters.AddWithValue("$p", clean);
                fcmd.ExecuteNonQuery();
            }
            tx.Commit();
            return true;
        }
    }

    public bool RenameProject(string oldName, string newName)
    {
        string oldClean = oldName.Trim();
        string newClean = newName.Trim().Replace("/", "-");
        if (string.IsNullOrWhiteSpace(oldClean) || string.IsNullOrWhiteSpace(newClean) || oldClean == newClean)
            return false;

        lock (_sync)
        {
            if (_disposed) return false;
            using var tx = _connection.BeginTransaction();
            using (var exists = _connection.CreateCommand())
            {
                exists.Transaction = tx;
                exists.CommandText = "SELECT COUNT(*) FROM projects WHERE name = $new;";
                exists.Parameters.AddWithValue("$new", newClean);
                if ((long)(exists.ExecuteScalar() ?? 0L) > 0) return false;
            }

            using (var updProj = _connection.CreateCommand())
            {
                updProj.Transaction = tx;
                updProj.CommandText = "UPDATE projects SET name = $new WHERE name = $old;";
                updProj.Parameters.AddWithValue("$new", newClean);
                updProj.Parameters.AddWithValue("$old", oldClean);
                if (updProj.ExecuteNonQuery() == 0) return false;
            }

            using (var updFld = _connection.CreateCommand())
            {
                updFld.Transaction = tx;
                updFld.CommandText = "UPDATE folders SET project_name = $new WHERE project_name = $old;";
                updFld.Parameters.AddWithValue("$new", newClean);
                updFld.Parameters.AddWithValue("$old", oldClean);
                updFld.ExecuteNonQuery();
            }

            var updates = new List<(string Id, string NextPath)>();
            using (var sel = _connection.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT id, folder_path FROM notes;";
                using var r = sel.ExecuteReader();
                while (r.Read())
                {
                    string id = r.GetString(0);
                    var (p, f) = ParseFolderPath(r.GetString(1));
                    if (string.Equals(p, oldClean, StringComparison.Ordinal))
                        updates.Add((id, CombineFolderPath(newClean, f)));
                }
            }
            foreach (var (id, nextPath) in updates)
            {
                using var un = _connection.CreateCommand();
                un.Transaction = tx;
                un.CommandText = "UPDATE notes SET folder_path = $fp WHERE id = $id;";
                un.Parameters.AddWithValue("$fp", nextPath);
                un.Parameters.AddWithValue("$id", id);
                un.ExecuteNonQuery();
            }

            tx.Commit();
            return true;
        }
    }

    public List<Guid> DeleteProject(string projectName)
    {
        var deletedNoteIds = new List<Guid>();
        string clean = projectName.Trim();
        if (string.IsNullOrWhiteSpace(clean)) return deletedNoteIds;

        lock (_sync)
        {
            if (_disposed) return deletedNoteIds;
            using var tx = _connection.BeginTransaction();
            using (var sel = _connection.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT id, folder_path FROM notes;";
                using var r = sel.ExecuteReader();
                while (r.Read())
                {
                    var (p, _) = ParseFolderPath(r.GetString(1));
                    if (string.Equals(p, clean, StringComparison.Ordinal))
                        deletedNoteIds.Add(Guid.Parse(r.GetString(0)));
                }
            }
            foreach (var nid in deletedNoteIds)
            {
                using var df = _connection.CreateCommand();
                df.Transaction = tx;
                df.CommandText = "DELETE FROM fts_content WHERE note_id = $id;";
                df.Parameters.AddWithValue("$id", nid.ToString("N"));
                df.ExecuteNonQuery();

                using var dn = _connection.CreateCommand();
                dn.Transaction = tx;
                dn.CommandText = "DELETE FROM notes WHERE id = $id;";
                dn.Parameters.AddWithValue("$id", nid.ToString("N"));
                dn.ExecuteNonQuery();
            }
            using (var dfld = _connection.CreateCommand())
            {
                dfld.Transaction = tx;
                dfld.CommandText = "DELETE FROM folders WHERE project_name = $p;";
                dfld.Parameters.AddWithValue("$p", clean);
                dfld.ExecuteNonQuery();
            }
            using (var dp = _connection.CreateCommand())
            {
                dp.Transaction = tx;
                dp.CommandText = "DELETE FROM projects WHERE name = $p;";
                dp.Parameters.AddWithValue("$p", clean);
                dp.ExecuteNonQuery();
            }
            tx.Commit();
        }
        EnsureDefaultProjectStructure();
        return deletedNoteIds;
    }

    public List<string> ListFolders(string projectName)
    {
        var result = new List<string>();
        lock (_sync)
        {
            if (_disposed) return result;
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT folder_name FROM folders WHERE project_name = $p ORDER BY sort_order ASC, folder_name COLLATE NOCASE ASC;";
            cmd.Parameters.AddWithValue("$p", projectName.Trim());
            using var r = cmd.ExecuteReader();
            while (r.Read()) result.Add(r.GetString(0));
        }
        return result;
    }

    public bool CreateFolder(string projectName, string folderName)
    {
        string pClean = projectName.Trim().Replace("/", "-");
        string fClean = folderName.Trim().Replace("/", "-");
        if (string.IsNullOrWhiteSpace(pClean) || string.IsNullOrWhiteSpace(fClean)) return false;

        lock (_sync)
        {
            if (_disposed) return false;
            using var tx = _connection.BeginTransaction();
            using (var ip = _connection.CreateCommand())
            {
                ip.Transaction = tx;
                ip.CommandText = "INSERT OR IGNORE INTO projects (name, sort_order) VALUES ($p, 1);";
                ip.Parameters.AddWithValue("$p", pClean);
                ip.ExecuteNonQuery();
            }
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO folders (project_name, folder_name, sort_order) VALUES ($p, $f, (SELECT COALESCE(MAX(sort_order), 0) + 1 FROM folders WHERE project_name = $p));";
            cmd.Parameters.AddWithValue("$p", pClean);
            cmd.Parameters.AddWithValue("$f", fClean);
            int rows = cmd.ExecuteNonQuery();
            tx.Commit();
            return rows > 0;
        }
    }

    public bool RenameFolder(string projectName, string oldFolder, string newFolder)
    {
        string pClean = projectName.Trim();
        string oldClean = oldFolder.Trim();
        string newClean = newFolder.Trim().Replace("/", "-");
        if (string.IsNullOrWhiteSpace(pClean) || string.IsNullOrWhiteSpace(oldClean) ||
            string.IsNullOrWhiteSpace(newClean) || oldClean == newClean)
            return false;

        lock (_sync)
        {
            if (_disposed) return false;
            using var tx = _connection.BeginTransaction();
            using (var uf = _connection.CreateCommand())
            {
                uf.Transaction = tx;
                uf.CommandText = "UPDATE folders SET folder_name = $new WHERE project_name = $p AND folder_name = $old;";
                uf.Parameters.AddWithValue("$new", newClean);
                uf.Parameters.AddWithValue("$p", pClean);
                uf.Parameters.AddWithValue("$old", oldClean);
                if (uf.ExecuteNonQuery() == 0) return false;
            }
            string oldFull = CombineFolderPath(pClean, oldClean);
            string newFull = CombineFolderPath(pClean, newClean);
            using (var un = _connection.CreateCommand())
            {
                un.Transaction = tx;
                un.CommandText = "UPDATE notes SET folder_path = $newFull WHERE folder_path = $oldFull;";
                un.Parameters.AddWithValue("$newFull", newFull);
                un.Parameters.AddWithValue("$oldFull", oldFull);
                un.ExecuteNonQuery();
            }
            tx.Commit();
            return true;
        }
    }

    public void UpdateNoteFolder(Guid noteId, string folderPath)
    {
        var (proj, fold) = ParseFolderPath(folderPath);
        string combined = CombineFolderPath(proj, fold);
        lock (_sync)
        {
            if (_disposed) return;
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE notes SET folder_path = $fp WHERE id = $id;";
            cmd.Parameters.AddWithValue("$fp", combined);
            cmd.Parameters.AddWithValue("$id", noteId.ToString("N"));
            cmd.ExecuteNonQuery();
        }
        CreateFolder(proj, fold);
    }

    public void UpsertNote(DocumentManifest manifest, long estimatedSizeBytes = 0)
    {
        lock (_sync)
        {
            if (_disposed) return;
            using var tx = _connection.BeginTransaction();
            var (projName, foldName) = ParseFolderPath(manifest.FolderPath);
            string normalizedFolderPath = CombineFolderPath(projName, foldName);
            using (var ip = _connection.CreateCommand())
            {
                ip.Transaction = tx;
                ip.CommandText = "INSERT OR IGNORE INTO projects (name, sort_order) VALUES ($p, 1);";
                ip.Parameters.AddWithValue("$p", projName);
                ip.ExecuteNonQuery();
            }
            using (var ifld = _connection.CreateCommand())
            {
                ifld.Transaction = tx;
                ifld.CommandText = "INSERT OR IGNORE INTO folders (project_name, folder_name, sort_order) VALUES ($p, $f, 1);";
                ifld.Parameters.AddWithValue("$p", projName);
                ifld.Parameters.AddWithValue("$f", foldName);
                ifld.ExecuteNonQuery();
            }

            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO notes (id, folder_path, title, tags_json, page_count, is_favorite, is_pdf_backed, estimated_size_bytes, updated_at_unix)
                    VALUES ($id, $folder, $title, $tags, $pages, $fav, $pdf, $size, $updated)
                    ON CONFLICT(id) DO UPDATE SET
                        folder_path = excluded.folder_path,
                        title = excluded.title,
                        tags_json = excluded.tags_json,
                        page_count = excluded.page_count,
                        is_favorite = excluded.is_favorite,
                        is_pdf_backed = excluded.is_pdf_backed,
                        estimated_size_bytes = excluded.estimated_size_bytes,
                        updated_at_unix = excluded.updated_at_unix;
                    """;
                cmd.Parameters.AddWithValue("$id", manifest.Id.ToString("N"));
                cmd.Parameters.AddWithValue("$folder", normalizedFolderPath);
                cmd.Parameters.AddWithValue("$title", manifest.Title);
                cmd.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(manifest.Tags));
                cmd.Parameters.AddWithValue("$pages", manifest.PageOrder.Count);
                cmd.Parameters.AddWithValue("$fav", manifest.IsFavorite ? 1 : 0);
                cmd.Parameters.AddWithValue("$pdf", manifest.IsPdfBacked ? 1 : 0);
                cmd.Parameters.AddWithValue("$size", estimatedSizeBytes);
                cmd.Parameters.AddWithValue("$updated", manifest.UpdatedAtUtc.ToUnixTimeSeconds());
                cmd.ExecuteNonQuery();
            }

            // Keep title indexed in FTS5
            using (var del = _connection.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM fts_content WHERE note_id = $id AND source_type = 'title';";
                del.Parameters.AddWithValue("$id", manifest.Id.ToString("N"));
                del.ExecuteNonQuery();
            }
            using (var ins = _connection.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO fts_content (note_id, page_id, source_type, content, bbox_json) VALUES ($id, '', 'title', $content, '');";
                ins.Parameters.AddWithValue("$id", manifest.Id.ToString("N"));
                ins.Parameters.AddWithValue("$content", manifest.Title);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void IndexPageContent(Guid noteId, Guid pageId, string sourceType, string content, RectF? bounds = null)
    {
        lock (_sync)
        {
            if (_disposed) return;
            using var tx = _connection.BeginTransaction();
            using (var del = _connection.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM fts_content WHERE note_id = $nid AND page_id = $pid AND source_type = $src;";
                del.Parameters.AddWithValue("$nid", noteId.ToString("N"));
                del.Parameters.AddWithValue("$pid", pageId.ToString("N"));
                del.Parameters.AddWithValue("$src", sourceType);
                del.ExecuteNonQuery();
            }
            if (!string.IsNullOrWhiteSpace(content))
            {
                using var ins = _connection.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO fts_content (note_id, page_id, source_type, content, bbox_json) VALUES ($nid, $pid, $src, $content, $bbox);";
                ins.Parameters.AddWithValue("$nid", noteId.ToString("N"));
                ins.Parameters.AddWithValue("$pid", pageId.ToString("N"));
                ins.Parameters.AddWithValue("$src", sourceType);
                ins.Parameters.AddWithValue("$content", content);
                ins.Parameters.AddWithValue("$bbox", bounds.HasValue ? JsonSerializer.Serialize(bounds.Value) : string.Empty);
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<SearchHit> Search(string query, int limit = 50)
    {
        var results = new List<SearchHit>();
        if (string.IsNullOrWhiteSpace(query)) return results;

        lock (_sync)
        {
            if (_disposed) return results;
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT note_id, page_id, source_type, snippet(fts_content, 3, '[', ']', '…', 12), bbox_json
                FROM fts_content
                WHERE fts_content MATCH $q
                ORDER BY rank
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$q", query);
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var noteId = Guid.Parse(reader.GetString(0));
                var pageStr = reader.GetString(1);
                Guid? pageId = string.IsNullOrEmpty(pageStr) ? null : Guid.Parse(pageStr);
                results.Add(new SearchHit(
                    noteId,
                    pageId,
                    reader.GetString(2),
                    reader.GetString(3),
                    string.IsNullOrEmpty(reader.GetString(4)) ? null : reader.GetString(4)));
            }
            return results;
        }
    }

    public List<CatalogNoteSummary> ListNotes(string? folderPrefix = null)
    {
        var list = new List<CatalogNoteSummary>();
        lock (_sync)
        {
            if (_disposed) return list;
            using var cmd = _connection.CreateCommand();
            if (string.IsNullOrEmpty(folderPrefix) || folderPrefix == "All Notes")
            {
                cmd.CommandText = "SELECT id, folder_path, title, tags_json, page_count, is_favorite, is_pdf_backed, estimated_size_bytes, updated_at_unix FROM notes ORDER BY updated_at_unix DESC;";
            }
            else
            {
                cmd.CommandText = "SELECT id, folder_path, title, tags_json, page_count, is_favorite, is_pdf_backed, estimated_size_bytes, updated_at_unix FROM notes WHERE folder_path LIKE $prefix ORDER BY updated_at_unix DESC;";
                cmd.Parameters.AddWithValue("$prefix", folderPrefix + "%");
            }

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var tags = JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? new();
                list.Add(new CatalogNoteSummary(
                    Guid.Parse(r.GetString(0)),
                    r.GetString(1),
                    r.GetString(2),
                    tags,
                    r.GetInt32(4),
                    r.GetInt32(5) == 1,
                    r.GetInt32(6) == 1,
                    r.GetInt64(7),
                    DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(8))));
            }
            return list;
        }
    }

    public void DeleteNote(Guid noteId)
    {
        lock (_sync)
        {
            if (_disposed) return;
            using var tx = _connection.BeginTransaction();
            using (var delFts = _connection.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM fts_content WHERE note_id = $id;";
                delFts.Parameters.AddWithValue("$id", noteId.ToString("N"));
                delFts.ExecuteNonQuery();
            }
            using (var delNote = _connection.CreateCommand())
            {
                delNote.Transaction = tx;
                delNote.CommandText = "DELETE FROM notes WHERE id = $id;";
                delNote.Parameters.AddWithValue("$id", noteId.ToString("N"));
                delNote.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _connection.Dispose();
        }
    }
}
