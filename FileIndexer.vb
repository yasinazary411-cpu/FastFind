
Imports System.IO
Imports System.Windows.Forms
Imports Microsoft.Data.Sqlite

Public Class FileIndexer

    Public Shared Sub ScanDrive(drivePath As String)

        If Not Directory.Exists(drivePath) Then Return

        Dim dbPath As String =
            Path.Combine(Application.StartupPath, "FastFind.db")

        Using connection As New SqliteConnection(
            "Data Source=" & dbPath)

            connection.Open()

            ScanDirectory(drivePath, connection)

        End Using

    End Sub

    Private Shared Sub ScanDirectory(
        folderPath As String,
        connection As SqliteConnection)

        Try
            ' Scan files
            For Each filePath As String In Directory.EnumerateFiles(folderPath)

                Try
                    Dim info As New FileInfo(filePath)

                    SaveItem(
                        info.Name,
                        info.FullName,
                        info.Length,
                        info.LastWriteTime,
                        connection)

                Catch ex As UnauthorizedAccessException
                Catch ex As IOException
                End Try

            Next

            ' Scan subfolders
            For Each subFolder As String In Directory.EnumerateDirectories(folderPath)

                Try
                    Dim info As New DirectoryInfo(subFolder)

                    SaveItem(
                        info.Name,
                        info.FullName,
                        0,
                        info.LastWriteTime,
                        connection)

                    ScanDirectory(subFolder, connection)

                Catch ex As UnauthorizedAccessException
                Catch ex As IOException
                End Try

            Next

        Catch ex As UnauthorizedAccessException
        Catch ex As IOException
        End Try

    End Sub

    Private Shared Sub SaveItem(
        name As String,
        fullPath As String,
        size As Long,
        lastWrite As DateTime,
        connection As SqliteConnection)

        Dim sql As String =
            "INSERT INTO Files (Name, Path, Size, LastWriteTime) " &
            "VALUES (@name, @path, @size, @time) " &
            "ON CONFLICT(Path) DO NOTHING;"

        Using command As New SqliteCommand(sql, connection)

            command.Parameters.AddWithValue("@name", name)
            command.Parameters.AddWithValue("@path", fullPath)
            command.Parameters.AddWithValue("@size", size)
            command.Parameters.AddWithValue(
                "@time", lastWrite.ToString("yyyy-MM-dd HH:mm:ss"))

            command.ExecuteNonQuery()

        End Using

    End Sub

End Class
