// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Progmasoft.Tazel.CadreCeleste;

/// <summary>
/// Persists and restores <see cref="GraphSnapshot"/> metadata in SQLite so a restarted Tazel daemon can resume
/// incremental pruning without rebuilding unchanged graph state.
/// </summary>
public static class CadreCelesteStore
{
    /// <summary>SQLite <c>user_version</c> schema version for Cadre Celeste graph persistence.</summary>
    public static int SchemaVersion { get; } = 2;

    /// <summary>Atomically writes <paramref name="snapshot"/> to <paramref name="path"/>.</summary>
    public static void Save(string path, GraphSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(snapshot);

        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(dir);

        var tempPath = Path.Combine(dir, $".cadre-celeste-{Guid.NewGuid():N}.sqlite3");
        try
        {
            WriteDatabase(tempPath, snapshot);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    /// <summary>Loads a persisted <see cref="GraphSnapshot"/> from <paramref name="path"/>.</summary>
    public static GraphSnapshot Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var fullPath = Path.GetFullPath(path);
        var cs = new SqliteConnectionStringBuilder { DataSource = fullPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();

        VerifySchemaVersion(conn);
        var (revision, green, red, pruned, extra) = ReadMeta(conn);
        var edgesByNode = ReadEdges(conn);
        var nodes = ReadNodes(conn, edgesByNode);
        return new GraphSnapshot(revision, green, red, pruned, nodes) { Extra = extra };
    }

    private static void WriteDatabase(string path, GraphSnapshot snapshot)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();

        CreateSchema(conn);
        using var tx = conn.BeginTransaction();
        InsertMeta(conn, tx, snapshot);
        InsertNodesAndEdges(conn, tx, snapshot.Nodes);
        tx.Commit();
        SqliteConnection.ClearPool(conn);
    }

    private static void CreateSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "PRAGMA journal_mode = DELETE;\n" +
            "PRAGMA user_version = 2;\n" +
            "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);\n" +
            "CREATE TABLE nodes (id INTEGER PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL, is_input INTEGER NOT NULL, changed_at INTEGER NOT NULL, verified_at INTEGER NOT NULL, hash_hi INTEGER NOT NULL, hash_lo INTEGER NOT NULL, error_message TEXT, stamp TEXT);\n" +
            "CREATE TABLE edges (from_id INTEGER NOT NULL, ord INTEGER NOT NULL, to_kind TEXT NOT NULL, to_name TEXT NOT NULL, PRIMARY KEY (from_id, ord));";
        cmd.ExecuteNonQuery();
    }

    private static void InsertMeta(SqliteConnection conn, SqliteTransaction tx, GraphSnapshot snapshot)
    {
        InsertMetaPair(conn, tx, "revision", snapshot.Revision.ToString(CultureInfo.InvariantCulture));
        InsertMetaPair(conn, tx, "green_hits", snapshot.GreenHits.ToString(CultureInfo.InvariantCulture));
        InsertMetaPair(conn, tx, "red_evaluations", snapshot.RedEvaluations.ToString(CultureInfo.InvariantCulture));
        InsertMetaPair(conn, tx, "pruned_evaluations", snapshot.PrunedEvaluations.ToString(CultureInfo.InvariantCulture));
        foreach (var (key, value) in snapshot.Extra)
        {
            InsertMetaPair(conn, tx, ExtraPrefix + key, value);
        }
    }

    // The owner's entries in the meta table, apart from the engine's counters.
    private const string ExtraPrefix = "x:";

    private static void InsertMetaPair(SqliteConnection conn, SqliteTransaction tx, string key, string value)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($k, $v);";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private static void InsertNodesAndEdges(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<GraphNodeSnapshot> nodes)
    {
        var ordered = nodes.OrderBy(n => n.Key.Kind, StringComparer.Ordinal).ThenBy(n => n.Key.Name, StringComparer.Ordinal).ToList();
        for (var id = 0; id < ordered.Count; id++)
        {
            var node = ordered[id];
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO nodes (id, kind, name, is_input, changed_at, verified_at, hash_hi, hash_lo, error_message, stamp) VALUES ($id, $k, $n, $inp, $chg, $ver, $hi, $lo, $err, $stamp);";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$k", node.Key.Kind);
                cmd.Parameters.AddWithValue("$n", node.Key.Name);
                cmd.Parameters.AddWithValue("$inp", node.IsInput ? 1 : 0);
                cmd.Parameters.AddWithValue("$chg", node.ChangedAt);
                cmd.Parameters.AddWithValue("$ver", node.VerifiedAt);
                cmd.Parameters.AddWithValue("$hi", unchecked((long)node.Hash.High));
                cmd.Parameters.AddWithValue("$lo", unchecked((long)node.Hash.Low));
                cmd.Parameters.AddWithValue("$err", (object?)node.ErrorMessage ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$stamp", (object?)node.Stamp ?? DBNull.Value);
                cmd.ExecuteNonQuery();
            }

            for (var ord = 0; ord < node.Dependencies.Count; ord++)
            {
                var dep = node.Dependencies[ord];
                using var edgeCmd = conn.CreateCommand();
                edgeCmd.Transaction = tx;
                edgeCmd.CommandText = "INSERT INTO edges (from_id, ord, to_kind, to_name) VALUES ($fid, $ord, $tk, $tn);";
                edgeCmd.Parameters.AddWithValue("$fid", id);
                edgeCmd.Parameters.AddWithValue("$ord", ord);
                edgeCmd.Parameters.AddWithValue("$tk", dep.Kind);
                edgeCmd.Parameters.AddWithValue("$tn", dep.Name);
                edgeCmd.ExecuteNonQuery();
            }
        }
    }

    private static void VerifySchemaVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version != SchemaVersion)
        {
            throw new InvalidDataException($"unsupported Cadre Celeste store schema version {version} (expected {SchemaVersion})");
        }
    }

    private static (long Revision, long Green, long Red, long Pruned, Dictionary<string, string> Extra) ReadMeta(SqliteConnection conn)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        var extra = new Dictionary<string, string>(StringComparer.Ordinal);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM meta;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            if (key.StartsWith(ExtraPrefix, StringComparison.Ordinal))
            {
                extra[key[ExtraPrefix.Length..]] = reader.GetString(1);
            }
            else
            {
                map[key] = long.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
            }
        }

        return (
            map.GetValueOrDefault("revision"),
            map.GetValueOrDefault("green_hits"),
            map.GetValueOrDefault("red_evaluations"),
            map.GetValueOrDefault("pruned_evaluations"),
            extra);
    }

    private static Dictionary<int, List<NodeKey>> ReadEdges(SqliteConnection conn)
    {
        var edges = new Dictionary<int, List<NodeKey>>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT from_id, to_kind, to_name FROM edges ORDER BY from_id, ord;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var fromId = reader.GetInt32(0);
            if (!edges.TryGetValue(fromId, out var list))
            {
                list = [];
                edges[fromId] = list;
            }

            list.Add(new NodeKey(reader.GetString(1), reader.GetString(2)));
        }

        return edges;
    }

    private static List<GraphNodeSnapshot> ReadNodes(SqliteConnection conn, Dictionary<int, List<NodeKey>> edgesByNode)
    {
        var nodes = new List<GraphNodeSnapshot>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, kind, name, is_input, changed_at, verified_at, hash_hi, hash_lo, error_message, stamp FROM nodes ORDER BY id;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt32(0);
            var key = new NodeKey(reader.GetString(1), reader.GetString(2));
            var hash = new ContentHash(unchecked((ulong)reader.GetInt64(6)), unchecked((ulong)reader.GetInt64(7)));
            var err = reader.IsDBNull(8) ? null : reader.GetString(8);
            var deps = edgesByNode.TryGetValue(id, out var list) ? (IReadOnlyList<NodeKey>)list : [];
            var stamp = reader.IsDBNull(9) ? null : reader.GetString(9);
            nodes.Add(new GraphNodeSnapshot(key, reader.GetInt32(3) != 0, reader.GetInt64(4), reader.GetInt64(5), hash, false, err, deps, stamp));
        }

        return nodes;
    }
}
