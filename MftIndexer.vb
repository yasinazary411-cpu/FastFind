
Option Strict On
Option Explicit On

Imports System
Imports System.IO
Imports System.Text
Imports System.Collections.Generic
Imports System.Runtime.InteropServices
Imports Microsoft.Win32.SafeHandles

Public Class MftEntry

    Public Property Name As String
    Public Property FullPath As String
    Public Property IsDirectory As Boolean

End Class

Public NotInheritable Class MftIndexer

    Private Sub New()
    End Sub

    Private Const FSCTL_ENUM_USN_DATA As UInteger = &H900B3UI
    Private Const GENERIC_READ As UInteger = &H80000000UI

    Private Const FILE_SHARE_READ As UInteger = &H1UI
    Private Const FILE_SHARE_WRITE As UInteger = &H2UI
    Private Const FILE_SHARE_DELETE As UInteger = &H4UI

    Private Const OPEN_EXISTING As UInteger = 3UI

    Private Const ERROR_HANDLE_EOF As Integer = 38
    Private Const ERROR_MORE_DATA As Integer = 234

    Private Const USN_RECORD_V2 As UShort = 2US
    Private Const USN_RECORD_V2_HEADER_SIZE As Integer = 60

    Private Const FILE_REFERENCE_MASK As ULong = &HFFFFFFFFFFFFUL
    Private Const ROOT_FILE_REFERENCE As ULong = 5UL

    Private Const MFT_BUFFER_SIZE As Integer = 4 * 1024 * 1024
    Private Const PROGRESS_INTERVAL As Integer = 100

    <StructLayout(LayoutKind.Sequential)>
    Private Structure MftEnumData

        Public StartFileReferenceNumber As ULong
        Public LowUsn As Long
        Public HighUsn As Long

    End Structure

    Private Class UsnItem

        Public Property FileReferenceNumber As ULong
        Public Property ParentFileReferenceNumber As ULong
        Public Property Name As String
        Public Property IsDirectory As Boolean

    End Class

    <DllImport("kernel32.dll",
               CharSet:=CharSet.Unicode,
               SetLastError:=True)>
    Private Shared Function CreateFile(
        lpFileName As String,
        dwDesiredAccess As UInteger,
        dwShareMode As UInteger,
        lpSecurityAttributes As IntPtr,
        dwCreationDisposition As UInteger,
        dwFlagsAndAttributes As UInteger,
        hTemplateFile As IntPtr
    ) As SafeFileHandle
    End Function

    <DllImport("kernel32.dll",
               SetLastError:=True)>
    Private Shared Function DeviceIoControl(
        hDevice As SafeFileHandle,
        dwIoControlCode As UInteger,
        lpInBuffer As IntPtr,
        nInBufferSize As UInteger,
        <Out()> lpOutBuffer As Byte(),
        nOutBufferSize As UInteger,
        ByRef lpBytesReturned As UInteger,
        lpOverlapped As IntPtr
    ) As Boolean
    End Function

    ' =========================================================
    ' PUBLIC ENTRY POINT
    ' =========================================================

    Public Shared Function GetEntries(
        drive As String,
        Optional progress As Action(Of Integer) = Nothing
    ) As List(Of MftEntry)

        If String.IsNullOrWhiteSpace(drive) Then

            Throw New ArgumentException(
                "Drive path is not specified."
            )

        End If

        Dim letter As Char =
            Char.ToUpperInvariant(drive.Trim()(0))

        If letter < "A"c OrElse letter > "Z"c Then

            Throw New ArgumentException(
                "Invalid drive name."
            )

        End If

        Dim root As String = letter & ":\"

        Dim driveInfo As New DriveInfo(root)

        If Not driveInfo.IsReady Then

            Throw New IOException(
                "Drive is not ready: " & root
            )

        End If

        If String.Equals(
            driveInfo.DriveFormat,
            "NTFS",
            StringComparison.OrdinalIgnoreCase
        ) Then

            Return GetNtfsEntries(
                letter,
                root,
                progress
            )

        End If

        Return GetDirectoryEntries(
            root,
            progress
        )

    End Function

    ' =========================================================
    ' NTFS MFT WITH AUTOMATIC FALLBACK
    ' =========================================================

    Private Shared Function GetNtfsEntries(
        driveLetter As Char,
        root As String,
        progress As Action(Of Integer)
    ) As List(Of MftEntry)

        Dim volumePath As String =
            "\\.\" & driveLetter & ":"

        Dim reportedCount As Integer = 0

        Dim handle As SafeFileHandle =
            CreateFile(
                volumePath,
                GENERIC_READ,
                FILE_SHARE_READ Or
                FILE_SHARE_WRITE Or
                FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0UI,
                IntPtr.Zero
            )

        If handle Is Nothing OrElse handle.IsInvalid Then

            If handle IsNot Nothing Then
                handle.Dispose()
            End If

            Return GetDirectoryEntries(root, progress)

        End If

        Try

            Using handle

                Return EnumerateMft(
                    handle,
                    root,
                    progress,
                    reportedCount
                )

            End Using

        Catch

            ' Undo only progress updates that were
            ' successfully delivered to the callback.

            If reportedCount > 0 AndAlso progress IsNot Nothing Then

                Try
                    progress.Invoke(-reportedCount)
                Catch
                End Try

            End If

            ' Restart using normal directory enumeration.

            Return GetDirectoryEntries(root, progress)

        End Try

    End Function

    ' =========================================================
    ' NTFS ENUMERATION
    ' =========================================================

    Private Shared Function EnumerateMft(
        handle As SafeFileHandle,
        root As String,
        progress As Action(Of Integer),
        ByRef reportedCount As Integer
    ) As List(Of MftEntry)

        Dim records As New Dictionary(Of ULong, UsnItem)()

        Dim enumData As New MftEnumData With {
            .StartFileReferenceNumber = 0UL,
            .LowUsn = 0L,
            .HighUsn = Long.MaxValue
        }

        Dim inputSize As Integer =
            Marshal.SizeOf(GetType(MftEnumData))

        Dim inputPointer As IntPtr =
            Marshal.AllocHGlobal(inputSize)

        Dim buffer(MFT_BUFFER_SIZE - 1) As Byte

        Dim pendingProgress As Integer = 0

        Try

            Do

                Marshal.StructureToPtr(
                    enumData,
                    inputPointer,
                    False
                )

                Dim bytesReturned As UInteger = 0

                Dim success As Boolean =
                    DeviceIoControl(
                        handle,
                        FSCTL_ENUM_USN_DATA,
                        inputPointer,
                        CUInt(inputSize),
                        buffer,
                        CUInt(buffer.Length),
                        bytesReturned,
                        IntPtr.Zero
                    )

                Dim errorCode As Integer = 0

                If Not success Then

                    errorCode = Marshal.GetLastWin32Error()

                    If errorCode <> ERROR_HANDLE_EOF AndAlso
                       errorCode <> ERROR_MORE_DATA Then

                        Throw New IOException(
                            "MFT reading failed. Error code: " &
                            errorCode.ToString()
                        )

                    End If

                End If

                If bytesReturned <= 8UI Then
                    Exit Do
                End If

                Dim nextReference As ULong =
                    BitConverter.ToUInt64(buffer, 0)

                Dim parsedCount As Integer =
                    ParseUsnBuffer(
                        buffer,
                        CInt(bytesReturned),
                        records
                    )

                pendingProgress += parsedCount

                If pendingProgress >= PROGRESS_INTERVAL Then

                    If ReportProgress(
                        progress,
                        pendingProgress
                    ) Then

                        reportedCount += pendingProgress

                    End If

                    pendingProgress = 0

                End If

                If nextReference <= enumData.StartFileReferenceNumber Then
                    Exit Do
                End If

                enumData.StartFileReferenceNumber =
                    nextReference

                If errorCode = ERROR_HANDLE_EOF Then
                    Exit Do
                End If

            Loop

            ' Report remaining records.

            If pendingProgress > 0 Then

                If ReportProgress(
                    progress,
                    pendingProgress
                ) Then

                    reportedCount += pendingProgress

                End If

                pendingProgress = 0

            End If

        Finally

            Marshal.FreeHGlobal(inputPointer)

        End Try

        Return BuildEntries(records, root)

    End Function

    ' =========================================================
    ' REPORT PROGRESS
    ' =========================================================

    Private Shared Function ReportProgress(
        progress As Action(Of Integer),
        count As Integer
    ) As Boolean

        If progress Is Nothing OrElse count = 0 Then
            Return False
        End If

        Try

            progress.Invoke(count)

            Return True

        Catch

            ' A UI callback failure must not stop disk scanning.

            Return False

        End Try

    End Function

    ' =========================================================
    ' PARSE USN RECORDS
    ' =========================================================

    Private Shared Function ParseUsnBuffer(
        buffer As Byte(),
        bytesReturned As Integer,
        records As Dictionary(Of ULong, UsnItem)
    ) As Integer

        Dim offset As Integer = 8
        Dim parsedCount As Integer = 0

        While offset + USN_RECORD_V2_HEADER_SIZE <= bytesReturned

            Dim recordLength As Integer =
                CInt(BitConverter.ToUInt32(buffer, offset))

            If recordLength < USN_RECORD_V2_HEADER_SIZE OrElse
               offset + recordLength > bytesReturned Then

                Exit While

            End If

            Dim majorVersion As UShort =
                BitConverter.ToUInt16(buffer, offset + 4)

            If majorVersion = USN_RECORD_V2 Then

                Dim fileReference As ULong =
                    BitConverter.ToUInt64(buffer, offset + 8)

                Dim parentReference As ULong =
                    BitConverter.ToUInt64(buffer, offset + 16)

                Dim attributes As UInteger =
                    BitConverter.ToUInt32(buffer, offset + 52)

                Dim fileNameLength As Integer =
                    CInt(BitConverter.ToUInt16(buffer, offset + 56))

                Dim fileNameOffset As Integer =
                    CInt(BitConverter.ToUInt16(buffer, offset + 58))

                If fileNameLength > 0 AndAlso
                   fileNameOffset >= USN_RECORD_V2_HEADER_SIZE AndAlso
                   fileNameOffset + fileNameLength <= recordLength AndAlso
                   fileNameLength Mod 2 = 0 Then

                    Dim name As String =
                        Encoding.Unicode.GetString(
                            buffer,
                            offset + fileNameOffset,
                            fileNameLength
                        )

                    If Not String.IsNullOrWhiteSpace(name) Then

                        Dim item As New UsnItem With {
                            .FileReferenceNumber = fileReference,
                            .ParentFileReferenceNumber = parentReference,
                            .Name = name,
                            .IsDirectory =
                                (attributes And
                                 CUInt(FileAttributes.Directory)) <> 0UI
                        }

                        ' Count only new file references.
                        ' Updating an existing record must not
                        ' increase the progress counter again.

                        If Not records.ContainsKey(fileReference) Then

                            parsedCount += 1

                        End If

                        records(fileReference) = item

                    End If

                End If

            End If

            offset += recordLength

        End While

        Return parsedCount

    End Function

    ' =========================================================
    ' BUILD FULL PATHS
    ' =========================================================

    Private Shared Function BuildEntries(
        records As Dictionary(Of ULong, UsnItem),
        root As String
    ) As List(Of MftEntry)

        Dim result As New List(Of MftEntry)(records.Count)

        Dim pathCache As New Dictionary(Of ULong, String)()

        Dim rootReferences As New List(Of ULong)()

        For Each pair In records

            If IsRootReference(pair.Key) Then
                rootReferences.Add(pair.Key)
            End If

        Next

        For Each rootReference In rootReferences
            pathCache(rootReference) = root
        Next

        Dim visiting As New HashSet(Of ULong)()

        For Each pair In records

            Dim item As UsnItem = pair.Value

            If String.IsNullOrWhiteSpace(item.Name) Then
                Continue For
            End If

            If IsRootReference(item.FileReferenceNumber) Then
                Continue For
            End If

            Dim fullPath As String =
                ResolvePath(
                    item.FileReferenceNumber,
                    records,
                    pathCache,
                    visiting,
                    root
                )

            If String.IsNullOrWhiteSpace(fullPath) Then
                Continue For
            End If

            result.Add(
                New MftEntry With {
                    .Name = item.Name,
                    .FullPath = fullPath,
                    .IsDirectory = item.IsDirectory
                }
            )

        Next

        Return result

    End Function

    Private Shared Function ResolvePath(
        fileReference As ULong,
        records As Dictionary(Of ULong, UsnItem),
        cache As Dictionary(Of ULong, String),
        visiting As HashSet(Of ULong),
        root As String
    ) As String

        If IsRootReference(fileReference) Then
            Return root
        End If

        Dim cachedPath As String = Nothing

        If cache.TryGetValue(fileReference, cachedPath) Then
            Return cachedPath
        End If

        Dim item As UsnItem = Nothing

        If Not records.TryGetValue(fileReference, item) Then
            Return Nothing
        End If

        If Not visiting.Add(fileReference) Then
            Return Nothing
        End If

        Dim parentPath As String =
            ResolvePath(
                item.ParentFileReferenceNumber,
                records,
                cache,
                visiting,
                root
            )

        visiting.Remove(fileReference)

        If String.IsNullOrWhiteSpace(parentPath) Then
            Return Nothing
        End If

        Dim fullPath As String =
            Path.Combine(parentPath, item.Name)

        cache(fileReference) = fullPath

        Return fullPath

    End Function

    Private Shared Function IsRootReference(
        reference As ULong
    ) As Boolean

        Return (reference And FILE_REFERENCE_MASK) =
               ROOT_FILE_REFERENCE

    End Function

    ' =========================================================
    ' NORMAL DIRECTORY SCANNING
    ' =========================================================

    Private Shared Function GetDirectoryEntries(
        root As String,
        progress As Action(Of Integer)
    ) As List(Of MftEntry)

        Dim result As New List(Of MftEntry)()

        Dim pending As New Stack(Of String)()

        Dim pendingProgress As Integer = 0

        pending.Push(root)

        While pending.Count > 0

            Dim currentDirectory As String =
                pending.Pop()

            Try

                For Each itemPath As String In
                    Directory.EnumerateFileSystemEntries(
                        currentDirectory
                    )

                    Try

                        Dim attributes As FileAttributes =
                            File.GetAttributes(itemPath)

                        Dim isDirectory As Boolean =
                            (attributes And FileAttributes.Directory) <> 0

                        Dim trimmedPath As String =
                            itemPath.TrimEnd(
                                Path.DirectorySeparatorChar,
                                Path.AltDirectorySeparatorChar
                            )

                        Dim name As String =
                            Path.GetFileName(trimmedPath)

                        If String.IsNullOrWhiteSpace(name) Then
                            name = trimmedPath
                        End If

                        result.Add(
                            New MftEntry With {
                                .Name = name,
                                .FullPath = itemPath,
                                .IsDirectory = isDirectory
                            }
                        )

                        pendingProgress += 1

                        If pendingProgress >= PROGRESS_INTERVAL Then

                            ReportProgress(
                                progress,
                                pendingProgress
                            )

                            pendingProgress = 0

                        End If

                        If isDirectory AndAlso
                           (attributes And FileAttributes.ReparsePoint) = 0 Then

                            pending.Push(itemPath)

                        End If

                    Catch
                        ' Ignore inaccessible individual files or folders.
                    End Try

                Next

            Catch
                ' Ignore inaccessible directories.
            End Try

        End While

        If pendingProgress > 0 Then

            ReportProgress(
                progress,
                pendingProgress
            )

        End If

        Return result

    End Function

End Class
