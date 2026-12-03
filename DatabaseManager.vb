
Imports Microsoft.Data.Sqlite
Imports System.IO
Imports System.Data
Imports System.Collections.Generic
Imports System.Windows.Forms
Imports System.Text

Public Module DatabaseManager

    Private ReadOnly LocalDbPath As String =
        Path.Combine(Application.StartupPath, "LocalIndex.db")

    Private ReadOnly NetworkDbPath As String =
        Path.Combine(Application.StartupPath, "NetworkIndex.db")

    Private Const FTS_VERSION As String = "7"
    Private Const BATCH_SIZE As Integer = 2000

    ' =========================================================
    ' CONNECTIONS
    ' =========================================================

    Private Function OpenDb(path As String) As SqliteConnection

        Dim cn As New SqliteConnection(
            $"Data Source={path};Default Timeout=60;Pooling=True")

        cn.Open()

        Using cmd = cn.CreateCommand()

            cmd.CommandText =
                "PRAGMA busy_timeout=60000;
                 PRAGMA temp_store=MEMORY;"

            cmd.ExecuteNonQuery()

        End Using

        Return cn

    End Function

    Private Function OpenLocal() As SqliteConnection
        Return OpenDb(LocalDbPath)
    End Function

    Private Function OpenNetwork() As SqliteConnection
        Return OpenDb(NetworkDbPath)
    End Function

    ' =========================================================
    ' INITIALIZATION
    ' =========================================================

    Public Sub InitializeDatabase()

        InitializeFilesDatabase(LocalDbPath, True)
        InitializeFilesDatabase(NetworkDbPath, False)

    End Sub

    Private Sub InitializeFilesDatabase(
        path As String,
        isLocal As Boolean)

        Using cn = OpenDb(path)

            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    "PRAGMA journal_mode=WAL;
                     PRAGMA synchronous=NORMAL;

                     CREATE TABLE IF NOT EXISTS Files(
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Name TEXT NOT NULL DEFAULT '',
                        SearchName TEXT NOT NULL DEFAULT '',
                        CompactName TEXT NOT NULL DEFAULT '',
                        Path TEXT NOT NULL UNIQUE,
                        Size INTEGER NOT NULL DEFAULT 0,
                        LastWriteTime TEXT,
                        IsDirectory INTEGER NOT NULL DEFAULT 0
                     );

                     CREATE TABLE IF NOT EXISTS AppMetadata(
                        [Key] TEXT PRIMARY KEY,
                        Value TEXT NOT NULL
                     );"

                cmd.ExecuteNonQuery()

            End Using

            EnsureColumn(cn, "Files", "Name",
                         "TEXT NOT NULL DEFAULT ''")

            EnsureColumn(cn, "Files", "SearchName",
                         "TEXT NOT NULL DEFAULT ''")

            EnsureColumn(cn, "Files", "CompactName",
                         "TEXT NOT NULL DEFAULT ''")

            EnsureColumn(cn, "Files", "Size",
                         "INTEGER NOT NULL DEFAULT 0")

            EnsureColumn(cn, "Files", "LastWriteTime",
                         "TEXT")

            EnsureColumn(cn, "Files", "IsDirectory",
                         "INTEGER NOT NULL DEFAULT 0")

            ' تکمیل نام جست‌وجوی رکوردهای قدیمی
            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    "UPDATE Files
                     SET SearchName=UPPER(Name)
                     WHERE SearchName IS NULL OR SearchName='';"

                cmd.ExecuteNonQuery()

            End Using

            ' تکمیل نام فشرده رکوردهای قدیمی
            UpdateMissingCompactNames(cn)

            ' ایندکس‌های معمولی
            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    "CREATE INDEX IF NOT EXISTS IX_Files_Name
                     ON Files(Name COLLATE NOCASE);

                     CREATE INDEX IF NOT EXISTS IX_Files_SearchName
                     ON Files(SearchName);"

                cmd.ExecuteNonQuery()

            End Using

            ' جداول وضعیت ایندکس
            If isLocal Then

                Using cmd = cn.CreateCommand()

                    cmd.CommandText =
                        "CREATE TABLE IF NOT EXISTS IndexedDrives(
                            Drive TEXT PRIMARY KEY
                         );"

                    cmd.ExecuteNonQuery()

                End Using

            Else

                Using cmd = cn.CreateCommand()

                    cmd.CommandText =
                        "CREATE TABLE IF NOT EXISTS NetworkLocations(
                            Path TEXT PRIMARY KEY,
                            IsIndexed INTEGER NOT NULL DEFAULT 0
                         );"

                    cmd.ExecuteNonQuery()

                End Using

            End If

            InitializeFts(cn)

        End Using

    End Sub

    ' =========================================================
    ' COLUMN MIGRATION
    ' =========================================================

    Private Sub EnsureColumn(
        cn As SqliteConnection,
        tableName As String,
        columnName As String,
        columnDefinition As String)

        Dim exists As Boolean = False

        Using cmd = cn.CreateCommand()

            cmd.CommandText =
                $"PRAGMA table_info([{tableName}]);"

            Using r = cmd.ExecuteReader()

                While r.Read()

                    If String.Equals(
                        Convert.ToString(r("name")),
                        columnName,
                        StringComparison.OrdinalIgnoreCase) Then

                        exists = True
                        Exit While

                    End If

                End While

            End Using

        End Using

        If Not exists Then

            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    $"ALTER TABLE [{tableName}]
                      ADD COLUMN [{columnName}] {columnDefinition};"

                cmd.ExecuteNonQuery()

            End Using

        End If

    End Sub

    ' =========================================================
    ' COMPACT NAME
    ' =========================================================

    Private Function GetCompactName(value As String) As String

        If String.IsNullOrEmpty(value) Then
            Return ""
        End If

        Dim result As New StringBuilder()

        For Each ch As Char In value.ToUpperInvariant()

            If Not Char.IsWhiteSpace(ch) AndAlso
               ch <> "-"c AndAlso
               ch <> "_"c AndAlso
               ch <> "."c AndAlso
               ch <> "/"c AndAlso
               ch <> "\"c Then

                result.Append(ch)

            End If

        Next

        Return result.ToString()

    End Function

    Private Sub UpdateMissingCompactNames(cn As SqliteConnection)

        Dim oldEntries As New List(
            Of KeyValuePair(Of Long, String))()

        Using cmd = cn.CreateCommand()

            cmd.CommandText =
                "SELECT Id,Name
                 FROM Files
                 WHERE CompactName IS NULL
                    OR CompactName='';"

            Using r = cmd.ExecuteReader()

                While r.Read()

                    oldEntries.Add(
                        New KeyValuePair(Of Long, String)(
                            Convert.ToInt64(r("Id")),
                            Convert.ToString(r("Name"))
                        )
                    )

                End While

            End Using

        End Using

        If oldEntries.Count = 0 Then
            Return
        End If

        Using tr = cn.BeginTransaction()

            Using cmd = cn.CreateCommand()

                cmd.Transaction = tr

                cmd.CommandText =
                    "UPDATE Files
                     SET CompactName=@c
                     WHERE Id=@id;"

                Dim pCompact =
                    cmd.Parameters.Add("@c", SqliteType.Text)

                Dim pId =
                    cmd.Parameters.Add("@id", SqliteType.Integer)

                For Each item In oldEntries

                    pId.Value = item.Key
                    pCompact.Value = GetCompactName(item.Value)

                    cmd.ExecuteNonQuery()

                Next

            End Using

            tr.Commit()

        End Using

    End Sub

    ' =========================================================
    ' FTS5
    ' =========================================================

    Private Sub InitializeFts(cn As SqliteConnection)

        Dim ftsExists As Boolean = False
        Dim ftsCompatible As Boolean = False

        Using cmd = cn.CreateCommand()

            cmd.CommandText =
                "SELECT sql
                 FROM sqlite_master
                 WHERE type='table' AND name='FilesFts';"

            Dim value = cmd.ExecuteScalar()

            If value IsNot Nothing AndAlso value IsNot DBNull.Value Then

                ftsExists = True

                Dim sql As String =
                    Convert.ToString(value).ToLowerInvariant().
                    Replace(" ", "").
                    Replace(vbCr, "").
                    Replace(vbLf, "").
                    Replace(vbTab, "")

                ftsCompatible =
                    sql.Contains("searchname") AndAlso
                    sql.Contains("compactname") AndAlso
                    sql.Contains("trigram") AndAlso
                    sql.Contains("content='files'") AndAlso
                    sql.Contains("content_rowid='id'")

            End If

        End Using

        ' حذف تریگرهای قبلی
        Using cmd = cn.CreateCommand()

            cmd.CommandText =
                "DROP TRIGGER IF EXISTS Files_Insert;
                 DROP TRIGGER IF EXISTS Files_Delete;
                 DROP TRIGGER IF EXISTS Files_Update;"

            cmd.ExecuteNonQuery()

        End Using

        ' حذف FTS ناسازگار
        If ftsExists AndAlso Not ftsCompatible Then

            Using cmd = cn.CreateCommand()

                cmd.CommandText = "DROP TABLE FilesFts;"
                cmd.ExecuteNonQuery()

            End Using

            ftsExists = False

        End If

        ' ساخت FTS جدید
        If Not ftsExists Then

            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    "CREATE VIRTUAL TABLE FilesFts
                     USING fts5(
                        SearchName,
                        CompactName,
                        content='Files',
                        content_rowid='Id',
                        tokenize='trigram'
                     );"

                cmd.ExecuteNonQuery()

            End Using

        End If

        ' INSERT TRIGGER
        Using cmd = cn.CreateCommand()

            cmd.CommandText =
                "CREATE TRIGGER Files_Insert
                 AFTER INSERT ON Files
                 BEGIN
                    INSERT INTO FilesFts(
                        rowid,SearchName,CompactName
                    )
                    VALUES(
                        new.Id,new.SearchName,new.CompactName
                    );
                 END;"

            cmd.ExecuteNonQuery()

        End Using

        ' DELETE TRIGGER
        Using cmd = cn.CreateCommand()

            cmd.CommandText =
                "CREATE TRIGGER Files_Delete
                 AFTER DELETE ON Files
                 BEGIN
                    INSERT INTO FilesFts(
                        FilesFts,rowid,SearchName,CompactName
                    )
                    VALUES(
                        'delete',old.Id,old.SearchName,old.CompactName
                    );
                 END;"

            cmd.ExecuteNonQuery()

        End Using

        ' UPDATE TRIGGER
        Using cmd = cn.CreateCommand()

            cmd.CommandText =
                "CREATE TRIGGER Files_Update
                 AFTER UPDATE OF Name,SearchName,CompactName ON Files
                 BEGIN
                    INSERT INTO FilesFts(
                        FilesFts,rowid,SearchName,CompactName
                    )
                    VALUES(
                        'delete',old.Id,old.SearchName,old.CompactName
                    );

                    INSERT INTO FilesFts(
                        rowid,SearchName,CompactName
                    )
                    VALUES(
                        new.Id,new.SearchName,new.CompactName
                    );
                 END;"

            cmd.ExecuteNonQuery()

        End Using

        Dim version As String =
            GetMetadata(cn, "FTS_VERSION")

        ' بازسازی FTS در صورت تغییر نسخه یا ساخت جدید
        If version <> FTS_VERSION OrElse Not ftsExists Then

            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    "INSERT INTO FilesFts(FilesFts)
                     VALUES('rebuild');"

                cmd.ExecuteNonQuery()

            End Using

            SetMetadata(cn, "FTS_VERSION", FTS_VERSION)

        End If

    End Sub

    ' =========================================================
    ' METADATA
    ' =========================================================

    Private Function GetMetadata(
        cn As SqliteConnection,
        key As String) As String

        Using cmd = cn.CreateCommand()

            cmd.CommandText =
                "SELECT Value
                 FROM AppMetadata
                 WHERE [Key]=@k;"

            cmd.Parameters.AddWithValue("@k", key)

            Dim value = cmd.ExecuteScalar()

            If value Is Nothing OrElse value Is DBNull.Value Then
                Return ""
            End If

            Return Convert.ToString(value)

        End Using

    End Function

    Private Sub SetMetadata(
        cn As SqliteConnection,
        key As String,
        value As String)

        Using cmd = cn.CreateCommand()

            cmd.CommandText =
                "INSERT OR REPLACE INTO AppMetadata([Key],Value)
                 VALUES(@k,@v);"

            cmd.Parameters.AddWithValue("@k", key)
            cmd.Parameters.AddWithValue("@v", value)

            cmd.ExecuteNonQuery()

        End Using

    End Sub

    ' =========================================================
    ' SAVE ENTRIES
    ' =========================================================

    Public Sub SaveLocalEntries(entries As List(Of MftEntry))
        SaveEntries(entries, True)
    End Sub

    Public Sub SaveNetworkEntries(entries As List(Of MftEntry))
        SaveEntries(entries, False)
    End Sub

    Private Sub SaveEntries(
        entries As List(Of MftEntry),
        isLocal As Boolean)

        If entries Is Nothing OrElse entries.Count = 0 Then
            Return
        End If

        Using cn = If(isLocal, OpenLocal(), OpenNetwork())

            Dim startIndex As Integer = 0

            While startIndex < entries.Count

                Dim endIndex As Integer =
                    Math.Min(startIndex + BATCH_SIZE, entries.Count)

                Using tr = cn.BeginTransaction()

                    Using cmd = cn.CreateCommand()

                        cmd.Transaction = tr

                        cmd.CommandText =
                            "INSERT INTO Files
                             (Name,SearchName,CompactName,Path,
                              Size,LastWriteTime,IsDirectory)
                             VALUES
                             (@n,@s,@c,@p,0,NULL,@d)
                             ON CONFLICT(Path) DO UPDATE SET
                                Name=excluded.Name,
                                SearchName=excluded.SearchName,
                                CompactName=excluded.CompactName,
                                IsDirectory=excluded.IsDirectory;"

                        Dim pName =
                            cmd.Parameters.Add("@n", SqliteType.Text)

                        Dim pSearch =
                            cmd.Parameters.Add("@s", SqliteType.Text)

                        Dim pCompact =
                            cmd.Parameters.Add("@c", SqliteType.Text)

                        Dim pPath =
                            cmd.Parameters.Add("@p", SqliteType.Text)

                        Dim pDirectory =
                            cmd.Parameters.Add("@d", SqliteType.Integer)

                        cmd.Prepare()

                        For i As Integer = startIndex To endIndex - 1

                            Dim entry As MftEntry = entries(i)

                            If entry Is Nothing OrElse
                               String.IsNullOrWhiteSpace(entry.FullPath) Then

                                Continue For

                            End If

                            Dim name As String =
                                If(entry.Name,
                                   Path.GetFileName(entry.FullPath))

                            If String.IsNullOrWhiteSpace(name) Then
                                name = entry.FullPath
                            End If

                            pName.Value = name
                            pSearch.Value = name.ToUpperInvariant()
                            pCompact.Value = GetCompactName(name)
                            pPath.Value = entry.FullPath
                            pDirectory.Value =
                                If(entry.IsDirectory, 1, 0)

                            cmd.ExecuteNonQuery()

                        Next

                    End Using

                    tr.Commit()

                End Using

                startIndex = endIndex

            End While

        End Using

    End Sub

    ' =========================================================
    ' DRIVE STATUS
    ' =========================================================

    Public Function IsDriveIndexed(drive As String) As Boolean

        Using cn = OpenLocal()

            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    "SELECT COUNT(*)
                     FROM IndexedDrives
                     WHERE Drive=@d;"

                cmd.Parameters.AddWithValue("@d", drive)

                Return Convert.ToInt64(cmd.ExecuteScalar()) > 0

            End Using

        End Using

    End Function

    Public Sub MarkDriveIndexed(drive As String)

        Using cn = OpenLocal()

            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    "INSERT OR REPLACE INTO IndexedDrives(Drive)
                     VALUES(@d);"

                cmd.Parameters.AddWithValue("@d", drive)

                cmd.ExecuteNonQuery()

            End Using

        End Using

    End Sub

    ' =========================================================
    ' NETWORK LOCATIONS
    ' =========================================================

    Public Sub AddNetworkLocation(path As String)

        Using cn = OpenNetwork()

            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    "INSERT OR IGNORE INTO NetworkLocations(Path)
                     VALUES(@p);"

                cmd.Parameters.AddWithValue("@p", path)

                cmd.ExecuteNonQuery()

            End Using

        End Using

    End Sub

    Public Function IsNetworkLocationIndexed(path As String) As Boolean

        Using cn = OpenNetwork()

            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    "SELECT IsIndexed
                     FROM NetworkLocations
                     WHERE Path=@p;"

                cmd.Parameters.AddWithValue("@p", path)

                Dim value = cmd.ExecuteScalar()

                Return value IsNot Nothing AndAlso
                       value IsNot DBNull.Value AndAlso
                       Convert.ToInt32(value) = 1

            End Using

        End Using

    End Function

    Public Sub MarkNetworkLocationIndexed(path As String)

        Using cn = OpenNetwork()

            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    "UPDATE NetworkLocations
                     SET IsIndexed=1
                     WHERE Path=@p;"

                cmd.Parameters.AddWithValue("@p", path)

                cmd.ExecuteNonQuery()

            End Using

        End Using

    End Sub

    Public Function GetNetworkLocations() As List(Of String)

        Dim result As New List(Of String)()

        Using cn = OpenNetwork()

            Using cmd = cn.CreateCommand()

                cmd.CommandText =
                    "SELECT Path
                     FROM NetworkLocations
                     ORDER BY Path;"

                Using r = cmd.ExecuteReader()

                    While r.Read()
                        result.Add(Convert.ToString(r("Path")))
                    End While

                End Using

            End Using

        End Using

        Return result

    End Function

    ' =========================================================
    ' TOTAL COUNTS
    ' =========================================================

    Public Function GetTotalLocalCount() As Long

        Using cn = OpenLocal()

            Using cmd = cn.CreateCommand()

                cmd.CommandText = "SELECT COUNT(*) FROM Files;"

                Return Convert.ToInt64(cmd.ExecuteScalar())

            End Using

        End Using

    End Function

    Public Function GetTotalNetworkCount() As Long

        Using cn = OpenNetwork()

            Using cmd = cn.CreateCommand()

                cmd.CommandText = "SELECT COUNT(*) FROM Files;"

                Return Convert.ToInt64(cmd.ExecuteScalar())

            End Using

        End Using

    End Function

    ' =========================================================
    ' FTS QUERY HELPERS
    ' =========================================================

    Private Function EscapeFts(value As String) As String

        Return """" & value.Replace("""", """""") & """"

    End Function


    Private Function BuildFtsQuery(value As String) As String

        Dim original As String =
        value.Trim().ToUpperInvariant()

        Dim compact As String =
        GetCompactName(original)

        If compact.Length < 3 OrElse
       String.Equals(
           original,
           compact,
           StringComparison.Ordinal) Then

            Return "SearchName : " & EscapeFts(original)

        End If

        Dim result As String =
        "(SearchName : " & EscapeFts(original) &
        ") OR (CompactName : " & EscapeFts(compact) & ")"

        Return result

    End Function


    ' =========================================================
    ' SEARCH COUNT CORE
    ' =========================================================

    Private Function GetSearchCountCore(
        q As String,
        isLocal As Boolean) As Integer

        Dim s As String =
            If(q, "").Trim().ToUpperInvariant()

        Using cn = If(isLocal, OpenLocal(), OpenNetwork())

            Using cmd = cn.CreateCommand()

                If s.Length = 0 Then

                    cmd.CommandText =
                        "SELECT COUNT(*)
                         FROM Files;"

                ElseIf s.Length <= 2 Then

                    cmd.CommandText =
                        "SELECT COUNT(*)
                         FROM Files
                         WHERE instr(SearchName,@q)>0
                            OR instr(CompactName,@compact)>0;"

                    cmd.Parameters.AddWithValue("@q", s)

                    cmd.Parameters.AddWithValue(
                        "@compact",
                        GetCompactName(s)
                    )

                Else

                    cmd.CommandText =
                        "SELECT COUNT(*)
                         FROM Files f
                         WHERE f.Id IN
                         (
                            SELECT rowid
                            FROM FilesFts
                            WHERE FilesFts MATCH @q
                         );"

                    cmd.Parameters.AddWithValue(
                        "@q",
                        BuildFtsQuery(s)
                    )

                End If

                Return Convert.ToInt32(cmd.ExecuteScalar())

            End Using

        End Using

    End Function

    Public Function GetLocalSearchCount(q As String) As Integer
        Return GetSearchCountCore(q, True)
    End Function

    Public Function GetNetworkSearchCount(q As String) As Integer
        Return GetSearchCountCore(q, False)
    End Function

    ' =========================================================
    ' LOCAL PAGE
    ' =========================================================

    Public Function GetLocalFilesPage(
        q As String,
        offset As Integer,
        pageSize As Integer) As DataTable

        Return GetFilesPageCore(q, offset, pageSize, True)

    End Function

    ' =========================================================
    ' NETWORK PAGE
    ' =========================================================

    Public Function GetNetworkFilesPage(
        q As String,
        offset As Integer,
        pageSize As Integer) As DataTable

        Return GetFilesPageCore(q, offset, pageSize, False)

    End Function

    ' =========================================================
    ' PAGE QUERY
    ' =========================================================

    Private Function GetFilesPageCore(
        q As String,
        offset As Integer,
        pageSize As Integer,
        isLocal As Boolean) As DataTable

        Dim dt As New DataTable()

        Dim s As String =
            If(q, "").Trim().ToUpperInvariant()

        Dim safeOffset As Integer =
            Math.Max(0, offset)

        Dim safePageSize As Integer =
            Math.Max(1, pageSize)

        Using cn = If(isLocal, OpenLocal(), OpenNetwork())

            Using cmd = cn.CreateCommand()

                Dim whereSql As String = ""

                If s.Length >= 3 Then

                    whereSql =
                        " WHERE f.Id IN
                          (
                              SELECT rowid
                              FROM FilesFts
                              WHERE FilesFts MATCH @q
                          ) "

                    cmd.Parameters.AddWithValue(
                        "@q",
                        BuildFtsQuery(s)
                    )

                ElseIf s.Length > 0 Then

                    whereSql =
                        " WHERE instr(f.SearchName,@q)>0
                            OR instr(f.CompactName,@compact)>0 "

                    cmd.Parameters.AddWithValue("@q", s)

                    cmd.Parameters.AddWithValue(
                        "@compact",
                        GetCompactName(s)
                    )

                End If

                If s.Length = 0 Then

                    cmd.CommandText =
                        "SELECT
                            f.Name,
                            f.Path,
                            f.Size,
                            f.LastWriteTime
                         FROM Files f
                         ORDER BY
                            f.Name COLLATE NOCASE,
                            f.Path
                         LIMIT @lim OFFSET @off;"

                Else

                    cmd.CommandText =
                        "SELECT
                            f.Name,
                            f.Path,
                            f.Size,
                            f.LastWriteTime
                         FROM Files f " &
                        whereSql &
                        " ORDER BY
                            CASE
                                WHEN f.SearchName = @rankQ THEN 0

                                WHEN substr(
                                    f.SearchName,1,length(@rankQ)
                                ) = @rankQ THEN 1

                                WHEN instr(
                                    f.SearchName,@rankQ || ' '
                                ) > 0
                                OR instr(
                                    f.SearchName,@rankQ || '-'
                                ) > 0
                                OR instr(
                                    f.SearchName,@rankQ || '_'
                                ) > 0
                                OR instr(
                                    f.SearchName,@rankQ || '.'
                                ) > 0
                                OR instr(
                                    f.SearchName,@rankQ || '/'
                                ) > 0
                                OR instr(
                                    f.SearchName,@rankQ || char(92)
                                ) > 0
                                THEN 2

                                ELSE 3
                            END,

                            CASE
                                WHEN substr(
                                    f.SearchName,1,length(@rankQ)
                                ) = @rankQ
                                THEN length(f.SearchName)
                                ELSE 0
                            END,

                            f.Name COLLATE NOCASE,
                            f.Path

                         LIMIT @lim OFFSET @off;"

                    cmd.Parameters.AddWithValue("@rankQ", s)

                End If

                cmd.Parameters.AddWithValue("@lim", safePageSize)
                cmd.Parameters.AddWithValue("@off", safeOffset)

                Using r = cmd.ExecuteReader()

                    dt.Load(r)

                End Using

            End Using

        End Using

        Return dt

    End Function

End Module
