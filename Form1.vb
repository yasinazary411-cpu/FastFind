
Option Strict On
Option Explicit On

Imports System
Imports System.Collections.Generic
Imports System.Collections.Specialized
Imports System.Data
Imports System.Diagnostics
Imports System.IO
Imports System.Linq
Imports System.Drawing
Imports System.Runtime.InteropServices
Imports System.Threading
Imports System.Threading.Tasks
Imports System.Windows.Forms

Public Class Form1

    Private Const PAGE_SIZE As Integer = 128
    Private Const MAX_CACHED_PAGES As Integer = 32
    Private Const NAS_BATCH_SIZE As Integer = 2000
    Private Const SCAN_COUNTER_UPDATE_INTERVAL As Integer = 100
    Private Const MAX_ICON_CACHE As Integer = 512

    ' File icon cache. Normal file types are cached by extension;
    ' EXE/shortcut icons are cached by full path to preserve their own icons.
    Private ReadOnly IconCache As New Dictionary(Of String, Image)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly PendingIconLoads As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly IconCacheOrder As New Queue(Of String)()
    Private ReadOnly IconCacheLock As New Object()
    Private ReadOnly IconLoadSemaphore As New SemaphoreSlim(2, 2)
    Private ReadOnly DefaultFileIcon As Image = SystemIcons.Application.ToBitmap()

    Private Const SHGFI_ICON As UInteger = &H100UI
    Private Const SHGFI_SMALLICON As UInteger = &H1UI
    Private Const SHGFI_USEFILEATTRIBUTES As UInteger = &H10UI
    Private Const FILE_ATTRIBUTE_NORMAL As UInteger = &H80UI
    Private Const FILE_ATTRIBUTE_DIRECTORY As UInteger = &H10UI

    <StructLayout(LayoutKind.Sequential, CharSet:=CharSet.Auto)>
    Private Structure SHFILEINFO
        Public hIcon As IntPtr
        Public iIcon As Integer
        Public dwAttributes As UInteger
        <MarshalAs(UnmanagedType.ByValTStr, SizeConst:=260)>
        Public szDisplayName As String
        <MarshalAs(UnmanagedType.ByValTStr, SizeConst:=80)>
        Public szTypeName As String
    End Structure

    <DllImport("shell32.dll", CharSet:=CharSet.Auto)>
    Private Shared Function SHGetFileInfo(
        pszPath As String,
        dwFileAttributes As UInteger,
        ByRef psfi As SHFILEINFO,
        cbFileInfo As UInteger,
        uFlags As UInteger
    ) As IntPtr
    End Function

    <DllImport("user32.dll", SetLastError:=True)>
    Private Shared Function DestroyIcon(hIcon As IntPtr) As Boolean
    End Function

    Private WithEvents SearchTimer As New System.Windows.Forms.Timer()

    Private ReadOnly PageCache As New Dictionary(Of Integer, DataTable)()
    Private ReadOnly LoadingPages As New HashSet(Of String)()

    Private SearchRequestId As Integer = 0
    Private CurrentSearchText As String = ""

    Private LocalResultCount As Integer = 0
    Private NetworkResultCount As Integer = 0

    Private ScannedObjectCount As Long = 0

    Private IsSearching As Boolean = False
    Private IsIndexingLocal As Boolean = False
    Private IsIndexingNetwork As Boolean = False
    Private IsClosing As Boolean = False

    Private LocalIndexCancellation As CancellationTokenSource
    Private NetworkIndexCancellation As CancellationTokenSource

    ' Right-click menu
    Private ResultContextMenu As ContextMenuStrip
    Private OpenMenuItem As ToolStripMenuItem
    Private OpenLocationMenuItem As ToolStripMenuItem
    Private CopyFileMenuItem As ToolStripMenuItem
    Private CopyPathMenuItem As ToolStripMenuItem
    Private CopyNameMenuItem As ToolStripMenuItem
    Private PropertiesMenuItem As ToolStripMenuItem
    Private RefreshMenuItem As ToolStripMenuItem

    Private MainMenu As MenuStrip
    Private AboutMenuItem As ToolStripMenuItem

    Private Const BTC_ADDRESS As String = "bc1qkat373alccrfj9uell0vaynl5ymg03dzd85dlm"
    Private Const ETH_ADDRESS As String = "0x46aEf5907817d6e0C4ee599EAB8298384c1B48fF"
    Private Const SOL_ADDRESS As String = "5YxwzgdiMuG93oHGjz2R6f5ebrkLHUcv21AMBtfNgMBd"
    Private Const TRX_ADDRESS As String = "TUm3S8ekqXpypaiAEPAqMb6UWzxh8ya5ie"
    Private Const BNB_ADDRESS As String = "0x46aEf5907817d6e0C4ee599EAB8298384c1B48fF"

    Private Class SearchCountResult
        Public Property LocalCount As Integer
        Public Property NetworkCount As Integer
    End Class

    ' =========================================================
    ' FORM LOAD
    ' =========================================================

    Private Async Sub Form1_Load(
        sender As Object,
        e As EventArgs
    ) Handles MyBase.Load

        ' Size the window for the monitor on which it is opened.
        ConfigureResponsiveWindow()
        AddHandler Me.Resize, AddressOf Form1_ResponsiveResize

        SearchTimer.Interval = 250

        ConfigureMainMenu()
        ConfigureGrid()
        ApplyResponsiveLayout()

        Try

            DatabaseManager.InitializeDatabase()

        Catch ex As Exception

            MessageBox.Show(
                "Database initialization error:" &
                Environment.NewLine &
                ex.Message,
                "Database Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error
            )

            txtSearch.Enabled = False
            btnAddNas.Enabled = False

            Return

        End Try

        Try

            Dim localCount As Long =
                Await Task.Run(
                    Function()
                        Return DatabaseManager.GetTotalLocalCount()
                    End Function
                )

            Interlocked.Exchange(
                ScannedObjectCount,
                localCount
            )

            RefreshScannedCountLabel()

        Catch ex As Exception

            UpdateStatus(
                "Unable to load Local object count: " &
                ex.Message
            )

        End Try

        txtSearch.Enabled = True
        btnAddNas.Enabled = True

        dgvResults.RowCount = 0

        StartLocalIndexing()

        SearchRequestId += 1
        SearchTimer.Stop()
        SearchTimer.Start()

    End Sub

    ' =========================================================
    ' RESPONSIVE MAIN WINDOW
    ' =========================================================

    Private Sub ConfigureResponsiveWindow()

        Dim workingArea As Rectangle = Screen.FromControl(Me).WorkingArea

        ' Keep a comfortable margin around the application on every monitor.
        Dim targetWidth As Integer = CInt(workingArea.Width * 0.88)
        Dim targetHeight As Integer = CInt(workingArea.Height * 0.88)

        targetWidth = Math.Min(targetWidth, 1500)
        targetHeight = Math.Min(targetHeight, 950)

        Dim minWidth As Integer = Math.Min(760, Math.Max(480, workingArea.Width - 40))
        Dim minHeight As Integer = Math.Min(520, Math.Max(360, workingArea.Height - 40))

        Me.AutoSize = False
        Me.StartPosition = FormStartPosition.Manual
        Me.MinimumSize = New Size(minWidth, minHeight)
        Me.ClientSize = New Size(
            Math.Max(minWidth, targetWidth),
            Math.Max(minHeight, targetHeight)
        )

        Dim left As Integer = workingArea.Left + (workingArea.Width - Me.Width) \ 2
        Dim top As Integer = workingArea.Top + (workingArea.Height - Me.Height) \ 2
        Me.Location = New Point(Math.Max(workingArea.Left, left), Math.Max(workingArea.Top, top))

    End Sub

    Private Sub Form1_ResponsiveResize(sender As Object, e As EventArgs)
        ApplyResponsiveLayout()
    End Sub

    Private Sub ApplyResponsiveLayout()

        If Me.IsDisposed OrElse txtSearch Is Nothing OrElse dgvResults Is Nothing Then Return
        If Me.ClientSize.Width <= 0 OrElse Me.ClientSize.Height <= 0 Then Return

        Const margin As Integer = 12
        Const gap As Integer = 8
        Const statusLineHeight As Integer = 24

        Dim menuBottom As Integer = margin
        If MainMenu IsNot Nothing AndAlso Not MainMenu.IsDisposed Then
            menuBottom = MainMenu.Bottom + gap
        End If

        txtSearch.SetBounds(
            margin,
            menuBottom,
            Math.Max(100, Me.ClientSize.Width - (margin * 2)),
            Math.Max(26, txtSearch.PreferredHeight)
        )

        ' Reserve two rows at the bottom: the main status label and,
        ' directly underneath it, the Scanned Objects label.
        Dim bottomAreaHeight As Integer = (statusLineHeight * 2) + gap
        Dim bottomY As Integer = Me.ClientSize.Height - bottomAreaHeight - margin

        ' Keep the NAS controls together at the bottom-right.
        btnAddNas.SetBounds(
            Math.Max(margin, Me.ClientSize.Width - margin - btnAddNas.Width),
            bottomY + CInt((bottomAreaHeight - btnAddNas.Height) / 2),
            btnAddNas.Width,
            btnAddNas.Height
        )

        Dim nasTextWidth As Integer = Math.Min(300, Math.Max(130, CInt(Me.ClientSize.Width * 0.22)))
        txtNasAddress.SetBounds(
            Math.Max(margin, btnAddNas.Left - gap - nasTextWidth),
            bottomY + CInt((bottomAreaHeight - txtNasAddress.Height) / 2),
            nasTextWidth,
            txtNasAddress.Height
        )

        Dim statusWidth As Integer = Math.Max(100, txtNasAddress.Left - margin - gap)
        lblStatus.AutoSize = False
        lblStatus.AutoEllipsis = True
        lblStatus.TextAlign = ContentAlignment.MiddleLeft
        lblStatus.SetBounds(margin, bottomY, statusWidth, statusLineHeight)

        Dim scannedLabel As Label = TryCast(Me.Controls.Find("lblScannedCount", True).FirstOrDefault(), Label)
        If scannedLabel IsNot Nothing Then
            scannedLabel.AutoSize = False
            scannedLabel.AutoEllipsis = True
            scannedLabel.TextAlign = ContentAlignment.MiddleLeft
            scannedLabel.SetBounds(margin, bottomY + statusLineHeight + gap, statusWidth, statusLineHeight)
        End If

        Dim gridTop As Integer = txtSearch.Bottom + 5
        Dim gridHeight As Integer = Math.Max(100, bottomY - gridTop - gap)
        dgvResults.SetBounds(
            margin,
            gridTop,
            Math.Max(100, Me.ClientSize.Width - (margin * 2)),
            gridHeight
        )

    End Sub

    ' =========================================================
    ' MAIN MENU AND ABOUT WINDOW
    ' =========================================================

    Private Sub ConfigureMainMenu()

        MainMenu = New MenuStrip() With {
            .Name = "mainMenuStrip",
            .Dock = DockStyle.Top
        }

        AboutMenuItem = New ToolStripMenuItem("About")
        AddHandler AboutMenuItem.Click, AddressOf AboutMenuItem_Click
        MainMenu.Items.Add(AboutMenuItem)

        Me.MainMenuStrip = MainMenu
        Me.Controls.Add(MainMenu)
        MainMenu.BringToFront()

    End Sub

    Private Sub AboutMenuItem_Click(sender As Object, e As EventArgs)
        ShowAboutDialog()
    End Sub

    Private Sub ShowAboutDialog()

        Using aboutForm As New Form()

            aboutForm.Text = "About FastFind"
            aboutForm.StartPosition = FormStartPosition.CenterParent
            aboutForm.FormBorderStyle = FormBorderStyle.FixedDialog
            aboutForm.MaximizeBox = False
            aboutForm.MinimizeBox = False
            aboutForm.ShowInTaskbar = False
            aboutForm.ClientSize = New Size(590, 750)
            aboutForm.Font = New Font("Segoe UI", 9.0F, FontStyle.Regular)
            aboutForm.BackColor = Color.White
            aboutForm.Icon = Me.Icon

            Dim heading As New Label() With {
                .Text = "FastFind",
                .Font = New Font("Segoe UI", 23.0F, FontStyle.Bold),
                .ForeColor = Color.FromArgb(25, 100, 185),
                .AutoSize = True,
                .Location = New Point(22, 16)
            }

            Dim subtitle As New Label() With {
                .Text = "Fast and reliable file search",
                .Font = New Font("Segoe UI", 10.0F, FontStyle.Regular),
                .ForeColor = Color.DimGray,
                .AutoSize = True,
                .Location = New Point(26, 63)
            }

            Dim developer As New Label() With {
                .Text = "Developer: Yasin Azarshab" & Environment.NewLine &
                        "Email: yasinazary411@gmail.com" & Environment.NewLine &
                        "Version: 1.0.0  |  Copyright © 2026",
                .Font = New Font("Segoe UI", 9.5F, FontStyle.Regular),
                .Location = New Point(22, 108),
                .Size = New Size(545, 70),
                .AutoSize = False
            }

            Dim description As New Label() With {
                .Text = "FastFind has been developed with a lot of time, effort, and dedication to provide you with a fast and reliable file search experience." & Environment.NewLine & Environment.NewLine &
                        "I hope you find this application useful and that it makes your daily work easier." & Environment.NewLine & Environment.NewLine &
                        "If you enjoy using FastFind and would like to support its continued development, you are welcome to make a voluntary donation of any amount you wish to one of the wallet addresses below." & Environment.NewLine & Environment.NewLine &
                        "Every contribution, no matter how small, is greatly appreciated. Thank you for your support!",
                .Font = New Font("Segoe UI", 9.0F, FontStyle.Regular),
                .Location = New Point(22, 190),
                .Size = New Size(545, 178),
                .AutoSize = False
            }

            Dim donationHeading As New Label() With {
                .Text = "Cryptocurrency Donations",
                .Font = New Font("Segoe UI", 11.0F, FontStyle.Bold),
                .ForeColor = Color.FromArgb(25, 100, 185),
                .AutoSize = True,
                .Location = New Point(22, 378)
            }

            aboutForm.Controls.AddRange(New Control() {
                heading, subtitle, developer, description, donationHeading
            })

            Dim walletRows As New List(Of Tuple(Of String, String, String)) From {
                Tuple.Create("Bitcoin (BTC)", "Bitcoin network", BTC_ADDRESS),
                Tuple.Create("Ethereum (ETH)", "Ethereum network", ETH_ADDRESS),
                Tuple.Create("Solana (SOL)", "Solana network", SOL_ADDRESS),
                Tuple.Create("TRON (TRX)", "TRON network", TRX_ADDRESS),
                Tuple.Create("BNB", "BNB Smart Chain (BEP20)", BNB_ADDRESS)
            }

            Dim y As Integer = 414
            For Each wallet In walletRows

                Dim nameLabel As New Label() With {
                    .Text = wallet.Item1 & " – " & wallet.Item2,
                    .Font = New Font("Segoe UI", 8.5F, FontStyle.Bold),
                    .AutoSize = True,
                    .Location = New Point(22, y)
                }

                Dim addressBox As New TextBox() With {
                    .Text = wallet.Item3,
                    .ReadOnly = True,
                    .ShortcutsEnabled = True,
                    .Location = New Point(22, y + 22),
                    .Size = New Size(440, 25),
                    .Font = New Font("Consolas", 8.0F, FontStyle.Regular)
                }

                Dim copyButton As New Button() With {
                    .Text = "Copy",
                    .Location = New Point(472, y + 20),
                    .Size = New Size(90, 28),
                    .UseVisualStyleBackColor = True,
                    .Tag = wallet.Item3
                }
                AddHandler copyButton.Click, AddressOf CopyDonationAddress_Click

                aboutForm.Controls.Add(nameLabel)
                aboutForm.Controls.Add(addressBox)
                aboutForm.Controls.Add(copyButton)

                y += 52
            Next

            Dim closeButton As New Button() With {
                .Text = "Close",
                .DialogResult = DialogResult.OK,
                .Size = New Size(90, 30),
                .Location = New Point(472, 704)
            }
            aboutForm.Controls.Add(closeButton)
            aboutForm.AcceptButton = closeButton
            aboutForm.CancelButton = closeButton

            aboutForm.ShowDialog(Me)

        End Using

    End Sub

    Private Sub CopyDonationAddress_Click(sender As Object, e As EventArgs)

        Dim copyButton As Button = TryCast(sender, Button)
        If copyButton Is Nothing Then Return

        Dim address As String = TryCast(copyButton.Tag, String)
        If String.IsNullOrWhiteSpace(address) Then Return

        Try
            Clipboard.SetText(address)
            MessageBox.Show("Wallet address copied to clipboard.", "FastFind", MessageBoxButtons.OK, MessageBoxIcon.Information)
        Catch ex As Exception
            MessageBox.Show("Unable to copy the wallet address: " & ex.Message, "FastFind", MessageBoxButtons.OK, MessageBoxIcon.Warning)
        End Try

    End Sub

    ' =========================================================
    ' GRID CONFIGURATION
    ' =========================================================

    Private Sub ConfigureGrid()

        dgvResults.VirtualMode = True
        dgvResults.ReadOnly = True
        dgvResults.AllowUserToAddRows = False
        dgvResults.AllowUserToDeleteRows = False
        dgvResults.AllowUserToResizeRows = False
        dgvResults.AllowUserToResizeColumns = True
        dgvResults.MultiSelect = False
        dgvResults.AutoGenerateColumns = False
        dgvResults.RowHeadersVisible = False

        dgvResults.CellBorderStyle =
            DataGridViewCellBorderStyle.SingleVertical

        dgvResults.ColumnHeadersBorderStyle =
            DataGridViewHeaderBorderStyle.Single

        dgvResults.RowHeadersBorderStyle =
            DataGridViewHeaderBorderStyle.None

        dgvResults.AutoSizeRowsMode =
            DataGridViewAutoSizeRowsMode.None

        dgvResults.SelectionMode =
            DataGridViewSelectionMode.FullRowSelect

        dgvResults.Columns.Clear()

        Dim colIcon As New DataGridViewImageColumn With {
            .Name = "colIcon",
            .HeaderText = "",
            .Width = 28,
            .ImageLayout = DataGridViewImageCellLayout.Zoom,
            .Resizable = DataGridViewTriState.False,
            .SortMode = DataGridViewColumnSortMode.NotSortable
        }

        Dim colName As New DataGridViewTextBoxColumn With {
            .Name = "colName",
            .HeaderText = "File Name",
            .DataPropertyName = "Name",
            .Width = 360,
            .SortMode = DataGridViewColumnSortMode.NotSortable
        }

        Dim colPath As New DataGridViewTextBoxColumn With {
            .Name = "colPath",
            .HeaderText = "Path",
            .DataPropertyName = "Path",
            .AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            .SortMode = DataGridViewColumnSortMode.NotSortable
        }

        Dim colSize As New DataGridViewTextBoxColumn With {
            .Name = "colSize",
            .HeaderText = "Size",
            .DataPropertyName = "Size",
            .Width = 110,
            .SortMode = DataGridViewColumnSortMode.NotSortable
        }

        dgvResults.Columns.AddRange(
            New DataGridViewColumn() {
                colIcon,
                colName,
                colPath,
                colSize
            }
        )

        AddHandler dgvResults.CellValueNeeded,
            AddressOf dgvResults_CellValueNeeded

        AddHandler dgvResults.CellDoubleClick,
            AddressOf dgvResults_CellDoubleClick

        ' Select the row under the mouse when right-clicking.
        AddHandler dgvResults.CellMouseDown,
            AddressOf dgvResults_CellMouseDown

        ' Build the complete application context menu.
        ConfigureResultsContextMenu()


        dgvResults.Top = txtSearch.Bottom + 5

    End Sub


    ' =========================================================
    ' RIGHT-CLICK MENU CONFIGURATION
    ' =========================================================

    Private Sub ConfigureResultsContextMenu()

        ResultContextMenu = New ContextMenuStrip()

        OpenMenuItem = New ToolStripMenuItem("Open")
        OpenLocationMenuItem = New ToolStripMenuItem("Open Location")
        CopyFileMenuItem = New ToolStripMenuItem("Copy File")
        CopyPathMenuItem = New ToolStripMenuItem("Copy Path")
        CopyNameMenuItem = New ToolStripMenuItem("Copy Name")
        PropertiesMenuItem = New ToolStripMenuItem("Properties")
        RefreshMenuItem = New ToolStripMenuItem("Refresh Results")

        AddHandler OpenMenuItem.Click,
            AddressOf OpenMenuItem_Click

        AddHandler OpenLocationMenuItem.Click,
            AddressOf OpenLocationMenuItem_Click

        AddHandler CopyFileMenuItem.Click,
            AddressOf CopyFileMenuItem_Click

        AddHandler CopyPathMenuItem.Click,
            AddressOf CopyPathMenuItem_Click

        AddHandler CopyNameMenuItem.Click,
            AddressOf CopyNameMenuItem_Click

        AddHandler PropertiesMenuItem.Click,
            AddressOf PropertiesMenuItem_Click

        AddHandler RefreshMenuItem.Click,
            AddressOf RefreshMenuItem_Click

        AddHandler ResultContextMenu.Opening,
            AddressOf ResultContextMenu_Opening

        ResultContextMenu.Items.AddRange(
            New ToolStripItem() {
                OpenMenuItem,
                OpenLocationMenuItem,
                New ToolStripSeparator(),
                CopyFileMenuItem,
                CopyPathMenuItem,
                CopyNameMenuItem,
                New ToolStripSeparator(),
                PropertiesMenuItem,
                New ToolStripSeparator(),
                RefreshMenuItem
            }
        )

        dgvResults.ContextMenuStrip = ResultContextMenu

    End Sub

    Private Sub ResultContextMenu_Opening(
        sender As Object,
        e As System.ComponentModel.CancelEventArgs
    )

        If IsClosing Then
            e.Cancel = True
            Return
        End If

        Dim rowIndex As Integer = GetSelectedResultRowIndex()
        Dim path As String = GetPathAtRow(rowIndex)
        Dim hasPath As Boolean =
            Not String.IsNullOrWhiteSpace(path)

        OpenMenuItem.Enabled = hasPath
        OpenLocationMenuItem.Enabled = hasPath
        CopyFileMenuItem.Enabled = hasPath
        CopyPathMenuItem.Enabled = hasPath
        PropertiesMenuItem.Enabled = hasPath

        Dim fileName As String = GetNameAtRow(rowIndex)
        CopyNameMenuItem.Enabled =
            Not String.IsNullOrWhiteSpace(fileName)

        RefreshMenuItem.Enabled = True

        ' If the virtual page is not cached yet, request it.
        ' The user can right-click again after the page is loaded.
        If Not hasPath Then
            e.Cancel = True
        End If

    End Sub

    Private Function GetSelectedResultRowIndex() As Integer

        If dgvResults.CurrentCell IsNot Nothing Then
            Return dgvResults.CurrentCell.RowIndex
        End If

        If dgvResults.SelectedRows.Count > 0 Then
            Return dgvResults.SelectedRows(0).Index
        End If

        Return -1

    End Function

    Private Function GetNameAtRow(rowIndex As Integer) As String

        If rowIndex < 0 OrElse
           rowIndex >= dgvResults.RowCount Then

            Return Nothing

        End If

        Dim pageNumber As Integer = rowIndex \ PAGE_SIZE
        Dim rowInPage As Integer = rowIndex Mod PAGE_SIZE
        Dim page As DataTable = Nothing

        If Not PageCache.TryGetValue(pageNumber, page) Then
            RequestPageLoad(pageNumber)
            Return Nothing
        End If

        If page Is Nothing OrElse rowInPage >= page.Rows.Count Then
            Return Nothing
        End If

        Return Convert.ToString(page.Rows(rowInPage)("Name"))

    End Function

    Private Sub OpenLocationMenuItem_Click(
        sender As Object,
        e As EventArgs
    )

        If IsClosing Then Return

        Dim rowIndex As Integer = GetSelectedResultRowIndex()
        Dim path As String = GetPathAtRow(rowIndex)

        If String.IsNullOrWhiteSpace(path) Then Return

        Try

            If Directory.Exists(path) Then

                Process.Start(
                    New ProcessStartInfo With {
                        .FileName = "explorer.exe",
                        .Arguments = ChrW(34) & path & ChrW(34),
                        .UseShellExecute = True
                    }
                )

            ElseIf File.Exists(path) Then

                Process.Start(
                    New ProcessStartInfo With {
                        .FileName = "explorer.exe",
                        .Arguments = "/select," &
                                     ChrW(34) & path & ChrW(34),
                        .UseShellExecute = True
                    }
                )

            Else

                MessageBox.Show(
                    "The file or folder no longer exists.",
                    "Invalid Path",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information
                )

            End If

        Catch ex As Exception

            MessageBox.Show(
                "Unable to open the file location:" &
                Environment.NewLine &
                ex.Message,
                "Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
            )

        End Try

    End Sub

    Private Sub CopyFileMenuItem_Click(
        sender As Object,
        e As EventArgs
    )

        If IsClosing Then Return

        Dim path As String =
            GetPathAtRow(GetSelectedResultRowIndex())

        If String.IsNullOrWhiteSpace(path) Then Return

        Try

            If Not File.Exists(path) AndAlso
               Not Directory.Exists(path) Then

                MessageBox.Show(
                    "The file or folder no longer exists.",
                    "Invalid Path",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information
                )

                Return

            End If

            Dim fileList As New StringCollection()
            fileList.Add(path)
            Clipboard.SetFileDropList(fileList)

        Catch ex As Exception

            MessageBox.Show(
                "Unable to copy the file or folder:" &
                Environment.NewLine &
                ex.Message,
                "Clipboard Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
            )

        End Try

    End Sub

    Private Sub CopyPathMenuItem_Click(
        sender As Object,
        e As EventArgs
    )

        If IsClosing Then Return

        Dim path As String =
            GetPathAtRow(GetSelectedResultRowIndex())

        If String.IsNullOrWhiteSpace(path) Then Return

        Try
            Clipboard.SetText(path)
        Catch ex As Exception
            MessageBox.Show(
                "Unable to copy the path:" &
                Environment.NewLine &
                ex.Message,
                "Clipboard Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
            )
        End Try

    End Sub

    Private Sub CopyNameMenuItem_Click(
        sender As Object,
        e As EventArgs
    )

        If IsClosing Then Return

        Dim name As String =
            GetNameAtRow(GetSelectedResultRowIndex())

        If String.IsNullOrWhiteSpace(name) Then Return

        Try
            Clipboard.SetText(name)
        Catch ex As Exception
            MessageBox.Show(
                "Unable to copy the name:" &
                Environment.NewLine &
                ex.Message,
                "Clipboard Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
            )
        End Try

    End Sub

    Private Sub PropertiesMenuItem_Click(
        sender As Object,
        e As EventArgs
    )

        If IsClosing Then Return

        Dim path As String =
            GetPathAtRow(GetSelectedResultRowIndex())

        If String.IsNullOrWhiteSpace(path) Then Return

        Try

            If Not File.Exists(path) AndAlso
               Not Directory.Exists(path) Then

                MessageBox.Show(
                    "The file or folder no longer exists.",
                    "Invalid Path",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information
                )

                Return

            End If

            Process.Start(
                New ProcessStartInfo With {
                    .FileName = path,
                    .Verb = "properties",
                    .UseShellExecute = True
                }
            )

        Catch ex As Exception

            MessageBox.Show(
                "Unable to show file or folder properties:" &
                Environment.NewLine &
                ex.Message,
                "Properties Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
            )

        End Try

    End Sub

    Private Async Sub RefreshMenuItem_Click(
        sender As Object,
        e As EventArgs
    )

        If IsClosing Then Return

        SearchRequestId += 1
        SearchTimer.Stop()

        Await RefreshResultsAsync()

    End Sub

    ' =========================================================
    ' RIGHT CLICK: SELECT ROW
    ' =========================================================

    Private Sub dgvResults_CellMouseDown(
        sender As Object,
        e As DataGridViewCellMouseEventArgs
    )

        If IsClosing Then Return

        If e.Button <> MouseButtons.Right Then Return

        If e.RowIndex < 0 OrElse
           e.RowIndex >= dgvResults.RowCount Then

            Return

        End If

        dgvResults.ClearSelection()

        dgvResults.Rows(e.RowIndex).Selected = True

        Dim columnIndex As Integer = e.ColumnIndex

        If columnIndex < 0 OrElse
           columnIndex >= dgvResults.Columns.Count Then

            columnIndex = 0

        End If

        dgvResults.CurrentCell =
            dgvResults.Rows(e.RowIndex).Cells(columnIndex)

    End Sub

    ' =========================================================
    ' RIGHT CLICK MENU: OPEN
    ' =========================================================

    Private Sub OpenMenuItem_Click(
        sender As Object,
        e As EventArgs
    )

        If IsClosing Then Return

        If dgvResults.CurrentCell Is Nothing Then Return

        Dim rowIndex As Integer =
            dgvResults.CurrentCell.RowIndex

        OpenResultAtRow(rowIndex)

    End Sub

    ' =========================================================
    ' GET PATH FROM VIRTUAL GRID CACHE
    ' =========================================================

    Private Function GetPathAtRow(
        rowIndex As Integer
    ) As String

        If rowIndex < 0 OrElse
           rowIndex >= dgvResults.RowCount Then

            Return Nothing

        End If

        Dim pageNumber As Integer =
            rowIndex \ PAGE_SIZE

        Dim rowInPage As Integer =
            rowIndex Mod PAGE_SIZE

        Dim page As DataTable = Nothing

        If Not PageCache.TryGetValue(pageNumber, page) Then

            RequestPageLoad(pageNumber)

            UpdateStatus("Loading selected result...")

            Return Nothing

        End If

        If page Is Nothing OrElse
           rowInPage >= page.Rows.Count Then

            Return Nothing

        End If

        Return Convert.ToString(
            page.Rows(rowInPage)("Path")
        )

    End Function

    ' =========================================================
    ' OPEN SELECTED FILE OR DIRECTORY
    ' =========================================================

    Private Sub OpenResultAtRow(rowIndex As Integer)

        If IsClosing Then Return

        Dim path As String =
            GetPathAtRow(rowIndex)

        If String.IsNullOrWhiteSpace(path) Then
            Return
        End If

        Try

            If File.Exists(path) OrElse Directory.Exists(path) Then

                Process.Start(
                    New ProcessStartInfo With {
                        .FileName = path,
                        .UseShellExecute = True
                    }
                )

            Else

                MessageBox.Show(
                    "The file or folder no longer exists.",
                    "Invalid Path",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information
                )

            End If

        Catch ex As Exception

            MessageBox.Show(
                "Unable to open the file or folder:" &
                Environment.NewLine &
                ex.Message,
                "Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
            )

        End Try

    End Sub

    ' =========================================================
    ' SCANNED OBJECT COUNTER
    ' =========================================================

    Private Sub AddScannedObjects(count As Integer)

        If count = 0 Then Return

        Interlocked.Add(
            ScannedObjectCount,
            CLng(count)
        )

        If IsClosing OrElse
           IsDisposed OrElse
           Not IsHandleCreated Then

            Return

        End If

        Try

            If lblScannedCount.InvokeRequired Then

                lblScannedCount.BeginInvoke(
                    New Action(AddressOf RefreshScannedCountLabel)
                )

            Else

                RefreshScannedCountLabel()

            End If

        Catch
        End Try

    End Sub

    Private Sub RefreshScannedCountLabel()

        If IsClosing OrElse
           IsDisposed OrElse
           lblScannedCount.IsDisposed Then

            Return

        End If

        Dim total As Long =
            Interlocked.Read(ScannedObjectCount)

        lblScannedCount.Text =
            "Scanned Objects: " & total.ToString("N0")

    End Sub

    ' =========================================================
    ' LOCAL INDEXING
    ' =========================================================

    Private Async Sub StartLocalIndexing()

        If IsIndexingLocal OrElse IsClosing Then Return

        IsIndexingLocal = True

        Dim cts As New CancellationTokenSource()
        LocalIndexCancellation = cts

        Dim token As CancellationToken = cts.Token
        Dim errorMessage As String = Nothing

        Try

            Dim drives As DriveInfo() =
                Await Task.Run(
                    Function()
                        Return DriveInfo.GetDrives()
                    End Function,
                    token
                )

            For Each drive As DriveInfo In drives

                If token.IsCancellationRequested Then Exit For

                Dim driveName As String = drive.Name

                Try

                    Dim isUsableLocalDrive As Boolean =
                        Await Task.Run(
                            Function()

                                If drive.DriveType = DriveType.Network Then
                                    Return False
                                End If

                                Return drive.IsReady

                            End Function,
                            token
                        )

                    If Not isUsableLocalDrive Then
                        Continue For
                    End If

                    Dim alreadyIndexed As Boolean =
                        Await Task.Run(
                            Function()
                                Return DatabaseManager.IsDriveIndexed(
                                    driveName
                                )
                            End Function,
                            token
                        )

                    If alreadyIndexed Then
                        Continue For
                    End If

                    UpdateStatus("Indexing drive " & driveName)

                    Dim entries As List(Of MftEntry) =
                        Await Task.Run(
                            Function()
                                Return MftIndexer.GetEntries(
                                    driveName,
                                    AddressOf AddScannedObjects
                                )
                            End Function,
                            token
                        )

                    If token.IsCancellationRequested Then
                        Exit For
                    End If

                    If entries IsNot Nothing AndAlso
                       entries.Count > 0 Then

                        Await Task.Run(
                            Sub()
                                DatabaseManager.SaveLocalEntries(entries)
                            End Sub,
                            token
                        )

                    End If

                    If Not token.IsCancellationRequested Then

                        Await Task.Run(
                            Sub()
                                DatabaseManager.MarkDriveIndexed(driveName)
                            End Sub,
                            token
                        )

                    End If

                    If entries IsNot Nothing Then
                        entries.Clear()
                        entries = Nothing
                    End If

                Catch ex As OperationCanceledException

                    Exit For

                Catch ex As Exception

                    errorMessage =
                        "Indexing error on " &
                        driveName & ": " &
                        ex.Message

                    UpdateStatus(errorMessage)

                End Try

            Next

        Catch ex As OperationCanceledException

            ' Indexing was cancelled.

        Catch ex As Exception

            errorMessage = ex.Message

        Finally

            IsIndexingLocal = False

            If Object.ReferenceEquals(
                LocalIndexCancellation,
                cts
            ) Then

                LocalIndexCancellation = Nothing

            End If

            cts.Dispose()

        End Try

        If Not IsClosing AndAlso Not IsDisposed Then

            If String.IsNullOrWhiteSpace(errorMessage) Then

                UpdateStatus("Local drive indexing completed.")

            Else

                UpdateStatus(errorMessage)

            End If

            SearchRequestId += 1

            Await RefreshResultsAsync()

        End If

    End Sub

    ' =========================================================
    ' STATUS
    ' =========================================================

    Private Sub UpdateStatus(message As String)

        If IsClosing OrElse
           IsDisposed OrElse
           Not IsHandleCreated Then

            Return

        End If

        Try

            If InvokeRequired Then

                BeginInvoke(
                    New Action(
                        Sub()

                            If Not IsClosing AndAlso
                               Not IsDisposed Then

                                lblStatus.Text = message

                            End If

                        End Sub
                    )
                )

            Else

                lblStatus.Text = message

            End If

        Catch
        End Try

    End Sub

    ' =========================================================
    ' SEARCH TEXT CHANGED
    ' =========================================================

    Private Sub txtSearch_TextChanged(
        sender As Object,
        e As EventArgs
    ) Handles txtSearch.TextChanged

        If IsClosing Then Return

        SearchRequestId += 1

        SearchTimer.Stop()
        SearchTimer.Start()

    End Sub

    ' =========================================================
    ' SEARCH TIMER
    ' =========================================================

    Private Async Sub SearchTimer_Tick(
        sender As Object,
        e As EventArgs
    ) Handles SearchTimer.Tick

        SearchTimer.Stop()

        Await RefreshResultsAsync()

    End Sub

    ' =========================================================
    ' REFRESH SEARCH RESULTS
    ' =========================================================

    Private Async Function RefreshResultsAsync() As Task

        If IsClosing OrElse IsDisposed Then Return

        Dim requestId As Integer = SearchRequestId

        Dim searchText As String =
            txtSearch.Text.Trim()

        CurrentSearchText = searchText

        PageCache.Clear()

        LocalResultCount = 0
        NetworkResultCount = 0

        IsSearching = True

        Try

            dgvResults.RowCount = 0
            dgvResults.ClearSelection()
            dgvResults.Invalidate()

            UpdateStatus("Searching...")

            Dim counts As SearchCountResult =
                Await Task.Run(
                    Function()

                        Dim result As New SearchCountResult()

                        result.LocalCount =
                            DatabaseManager.GetLocalSearchCount(
                                searchText
                            )

                        result.NetworkCount =
                            DatabaseManager.GetNetworkSearchCount(
                                searchText
                            )

                        Return result

                    End Function
                )

            If IsClosing OrElse IsDisposed Then Return
            If requestId <> SearchRequestId Then Return

            LocalResultCount =
                Math.Max(0, counts.LocalCount)

            NetworkResultCount =
                Math.Max(0, counts.NetworkCount)

            Dim total As Long =
                CLng(LocalResultCount) +
                CLng(NetworkResultCount)

            Dim totalCount As Integer =
                CInt(Math.Min(total, Integer.MaxValue))

            dgvResults.RowCount = totalCount

            dgvResults.Invalidate()

            UpdateStatus(
                "Results: " &
                totalCount.ToString("N0") &
                " | Local: " &
                LocalResultCount.ToString("N0") &
                " | Network: " &
                NetworkResultCount.ToString("N0")
            )

            If totalCount > 0 Then
                RequestPageLoad(0)
            End If

        Catch ex As Exception

            If Not IsClosing AndAlso
               requestId = SearchRequestId Then

                UpdateStatus(
                    "Search error: " & ex.Message
                )

            End If

        Finally

            If requestId = SearchRequestId Then
                IsSearching = False
            End If

        End Try

    End Function

    ' =========================================================
    ' GRID VIRTUAL MODE
    ' =========================================================

    Private Sub dgvResults_CellValueNeeded(
        sender As Object,
        e As DataGridViewCellValueEventArgs
    )

        If IsClosing OrElse e.RowIndex < 0 Then Return

        If e.ColumnIndex < 0 OrElse
           e.ColumnIndex >= dgvResults.Columns.Count Then

            Return

        End If

        If e.RowIndex >= dgvResults.RowCount Then
            Return
        End If

        Dim pageNumber As Integer =
            e.RowIndex \ PAGE_SIZE

        Dim rowInPage As Integer =
            e.RowIndex Mod PAGE_SIZE

        Dim page As DataTable = Nothing

        If Not PageCache.TryGetValue(pageNumber, page) Then

            RequestPageLoad(pageNumber)

            e.Value = Nothing
            Return

        End If

        If page Is Nothing OrElse
           rowInPage >= page.Rows.Count Then

            e.Value = Nothing
            Return

        End If

        Dim row As DataRow = page.Rows(rowInPage)

        Select Case dgvResults.Columns(e.ColumnIndex).Name

            Case "colIcon"

                Dim iconPath As String = Convert.ToString(row("Path"))
                Dim isDirectory As Boolean = False

                If page.Columns.Contains("IsDirectory") AndAlso
                   Not row.IsNull("IsDirectory") Then

                    Try
                        isDirectory = Convert.ToBoolean(row("IsDirectory"))
                    Catch
                        isDirectory = False
                    End Try

                End If

                e.Value = GetCachedFileIcon(iconPath, isDirectory, e.RowIndex)

            Case "colName"

                e.Value = Convert.ToString(row("Name"))

            Case "colPath"

                e.Value = Convert.ToString(row("Path"))

            Case "colSize"

                Dim size As Long = 0

                If Not IsDBNull(row("Size")) Then

                    Long.TryParse(
                        Convert.ToString(row("Size")),
                        size
                    )

                End If

                e.Value = FormatFileSize(size)

        End Select

    End Sub

    ' =========================================================
    ' ASYNC FILE ICON CACHE
    ' =========================================================

    Private Function GetCachedFileIcon(
        filePath As String,
        isDirectory As Boolean,
        rowIndex As Integer
    ) As Image

        If String.IsNullOrWhiteSpace(filePath) Then
            Return DefaultFileIcon
        End If

        Dim cacheKey As String = GetIconCacheKey(filePath, isDirectory)

        SyncLock IconCacheLock

            Dim cached As Image = Nothing

            If IconCache.TryGetValue(cacheKey, cached) Then
                Return cached
            End If

            If PendingIconLoads.Contains(cacheKey) Then
                Return DefaultFileIcon
            End If

            PendingIconLoads.Add(cacheKey)

        End SyncLock

        Dim capturedPath As String = filePath
        Dim capturedDirectory As Boolean = isDirectory
        Dim capturedKey As String = cacheKey
        Dim capturedRowIndex As Integer = rowIndex
        Dim capturedSearchRequestId As Integer = SearchRequestId

        Task.Run(
            Sub()

                Dim loadedIcon As Image = Nothing
                Dim semaphoreEntered As Boolean = False

                Try
                    IconLoadSemaphore.Wait()
                    semaphoreEntered = True
                    loadedIcon = LoadShellIcon(capturedPath, capturedDirectory)
                Catch
                    loadedIcon = Nothing
                Finally
                    If semaphoreEntered Then IconLoadSemaphore.Release()
                End Try

                SyncLock IconCacheLock

                    PendingIconLoads.Remove(capturedKey)

                    If IsClosing Then

                        If loadedIcon IsNot Nothing Then loadedIcon.Dispose()
                        loadedIcon = Nothing

                    ElseIf loadedIcon IsNot Nothing Then

                        IconCache(capturedKey) = loadedIcon
                        IconCacheOrder.Enqueue(capturedKey)

                        While IconCache.Count > MAX_ICON_CACHE AndAlso
                              IconCacheOrder.Count > 0

                            Dim oldKey As String = IconCacheOrder.Dequeue()
                            Dim oldImage As Image = Nothing

                            If IconCache.TryGetValue(oldKey, oldImage) Then
                                IconCache.Remove(oldKey)
                                If oldImage IsNot Nothing Then oldImage.Dispose()
                            End If

                        End While

                    End If

                End SyncLock

                If IsClosing OrElse IsDisposed OrElse
                   Not IsHandleCreated Then

                    Return

                End If

                Try

                    BeginInvoke(
                        New Action(
                            Sub()
                                If IsClosing OrElse IsDisposed Then Return
                                If capturedSearchRequestId <> SearchRequestId Then Return
                                If capturedRowIndex < 0 OrElse
                                   capturedRowIndex >= dgvResults.RowCount Then Return

                                ' Refresh only visible icon cells that use this cache key.
                                Dim firstVisible As Integer = 0
                                Dim visibleCount As Integer = dgvResults.RowCount

                                If dgvResults.RowCount > 0 AndAlso
                                   dgvResults.FirstDisplayedScrollingRowIndex >= 0 Then
                                    firstVisible = dgvResults.FirstDisplayedScrollingRowIndex
                                    visibleCount = dgvResults.DisplayedRowCount(False)
                                End If

                                Dim lastVisible As Integer = Math.Min(
                                    dgvResults.RowCount - 1,
                                    firstVisible + Math.Max(visibleCount, 1) - 1
                                )

                                For visibleRow As Integer = firstVisible To lastVisible
                                    Dim visiblePageNumber As Integer = visibleRow \ PAGE_SIZE
                                    Dim visibleRowInPage As Integer = visibleRow Mod PAGE_SIZE
                                    Dim visiblePage As DataTable = Nothing

                                    If PageCache.TryGetValue(visiblePageNumber, visiblePage) AndAlso
                                       visiblePage IsNot Nothing AndAlso
                                       visibleRowInPage < visiblePage.Rows.Count Then

                                        Dim visiblePath As String = Convert.ToString(
                                            visiblePage.Rows(visibleRowInPage)("Path")
                                        )

                                        Dim visibleIsDirectory As Boolean = False
                                        If visiblePage.Columns.Contains("IsDirectory") AndAlso
                                           Not visiblePage.Rows(visibleRowInPage).IsNull("IsDirectory") Then
                                            Boolean.TryParse(
                                                Convert.ToString(visiblePage.Rows(visibleRowInPage)("IsDirectory")),
                                                visibleIsDirectory
                                            )
                                        End If

                                        If String.Equals(
                                            GetIconCacheKey(visiblePath, visibleIsDirectory),
                                            capturedKey,
                                            StringComparison.OrdinalIgnoreCase
                                        ) Then
                                            dgvResults.InvalidateCell(0, visibleRow)
                                        End If
                                    End If
                                Next
                            End Sub
                        )
                    )

                Catch
                End Try

            End Sub
        )

        Return DefaultFileIcon

    End Function

    Private Function GetIconCacheKey(
        filePath As String,
        isDirectory As Boolean
    ) As String

        If isDirectory Then
            Return "DIRECTORY"
        End If

        Dim extension As String = Path.GetExtension(filePath).ToLowerInvariant()

        Select Case extension
            Case ".exe", ".lnk", ".ico", ".scr"
                Return "PATH:" & filePath
            Case Else
                If String.IsNullOrEmpty(extension) Then
                    Return "EXTENSION:<NOEXT>"
                End If
                Return "EXTENSION:" & extension
        End Select

    End Function

    Private Function LoadShellIcon(
        filePath As String,
        isDirectory As Boolean
    ) As Image

        Dim info As New SHFILEINFO()
        Dim flags As UInteger = SHGFI_ICON Or SHGFI_SMALLICON
        Dim attributes As UInteger = FILE_ATTRIBUTE_NORMAL
        Dim iconSource As String = filePath

        If isDirectory Then

            iconSource = "FastFindFolder"
            attributes = FILE_ATTRIBUTE_DIRECTORY
            flags = flags Or SHGFI_USEFILEATTRIBUTES

        Else

            Dim extension As String = Path.GetExtension(filePath).ToLowerInvariant()

            If extension <> ".exe" AndAlso
               extension <> ".lnk" AndAlso
               extension <> ".ico" AndAlso
               extension <> ".scr" Then

                iconSource = "FastFindIcon" & extension
                flags = flags Or SHGFI_USEFILEATTRIBUTES

            End If

        End If

        Dim result As IntPtr = SHGetFileInfo(
            iconSource,
            attributes,
            info,
            CUInt(Marshal.SizeOf(Of SHFILEINFO)()),
            flags
        )

        If result = IntPtr.Zero OrElse info.hIcon = IntPtr.Zero Then
            Return CType(DefaultFileIcon.Clone(), Image)
        End If

        Try

            Dim extractedIcon As Icon = Icon.FromHandle(info.hIcon)
            Return extractedIcon.ToBitmap()

        Finally

            DestroyIcon(info.hIcon)

        End Try

    End Function

    ' =========================================================
    ' REQUEST PAGE
    ' =========================================================

    Private Sub RequestPageLoad(pageNumber As Integer)

        If IsClosing OrElse IsDisposed Then Return
        If pageNumber < 0 Then Return

        Dim firstRow As Long =
            CLng(pageNumber) * PAGE_SIZE

        If firstRow >= dgvResults.RowCount Then Return

        If PageCache.ContainsKey(pageNumber) Then Return

        Dim requestId As Integer = SearchRequestId

        Dim pageKey As String =
            requestId.ToString() & ":" & pageNumber.ToString()

        If LoadingPages.Contains(pageKey) Then Return

        LoadingPages.Add(pageKey)

        Dim searchText As String = CurrentSearchText
        Dim localCount As Integer = LocalResultCount
        Dim networkCount As Integer = NetworkResultCount

        LoadPageAsync(
            pageNumber,
            requestId,
            searchText,
            localCount,
            networkCount,
            pageKey
        )

    End Sub

    ' =========================================================
    ' LOAD PAGE
    ' =========================================================

    Private Async Function LoadPageAsync(
        pageNumber As Integer,
        requestId As Integer,
        searchText As String,
        localCount As Integer,
        networkCount As Integer,
        pageKey As String
    ) As Task

        Try

            Dim offset As Integer =
                pageNumber * PAGE_SIZE

            Dim page As DataTable =
                Await Task.Run(
                    Function()
                        Return GetMergedPage(
                            searchText,
                            offset,
                            PAGE_SIZE,
                            localCount,
                            networkCount
                        )
                    End Function
                )

            If IsClosing OrElse IsDisposed Then Return
            If requestId <> SearchRequestId Then Return

            If page Is Nothing Then

                Throw New InvalidOperationException(
                    "GetMergedPage returned Nothing."
                )

            End If

            If page.Rows.Count = 0 Then

                UpdateStatus(
                    "Page " & pageNumber.ToString() &
                    " returned no rows. Search: " & searchText
                )

                Return

            End If

            PageCache(pageNumber) = page

            While PageCache.Count > MAX_CACHED_PAGES

                Dim keyToRemove As Integer =
                    PageCache.Keys.First()

                PageCache.Remove(keyToRemove)

            End While

            UpdateStatus(
                "Results: " &
                (CLng(LocalResultCount) + CLng(NetworkResultCount)).ToString("N0") &
                " | Local: " &
                LocalResultCount.ToString("N0") &
                " | Network: " &
                NetworkResultCount.ToString("N0") &
                " | Page: " &
                pageNumber.ToString() &
                " (" &
                page.Rows.Count.ToString("N0") &
                " loaded)"
            )

            dgvResults.Invalidate()

        Catch ex As Exception

            If Not IsClosing AndAlso
               requestId = SearchRequestId Then

                UpdateStatus(
                    "Page loading error: " & ex.Message
                )

            End If

        Finally

            LoadingPages.Remove(pageKey)

        End Try

    End Function

    ' =========================================================
    ' MERGE LOCAL + NETWORK
    ' LOCAL RESULTS ALWAYS FIRST
    ' =========================================================

    Private Function GetMergedPage(
        searchText As String,
        offset As Integer,
        pageSize As Integer,
        localCount As Integer,
        networkCount As Integer
    ) As DataTable

        Dim result As DataTable = CreateResultTable()

        If pageSize <= 0 OrElse offset < 0 Then
            Return result
        End If

        Dim localTake As Integer = 0
        Dim networkTake As Integer = 0
        Dim networkOffset As Integer = 0

        If offset < localCount Then

            localTake = Math.Min(
                pageSize,
                localCount - offset
            )

            If localTake > 0 Then

                Dim localPage As DataTable =
                    DatabaseManager.GetLocalFilesPage(
                        searchText,
                        offset,
                        localTake
                    )

                MergeTables(result, localPage)

            End If

            networkTake = pageSize - localTake
            networkOffset = 0

        Else

            networkOffset = offset - localCount
            networkTake = pageSize

        End If

        If networkTake > 0 AndAlso
           networkOffset < networkCount Then

            Dim availableNetwork As Integer =
                networkCount - networkOffset

            networkTake = Math.Min(
                networkTake,
                availableNetwork
            )

            If networkTake > 0 Then

                Dim networkPage As DataTable =
                    DatabaseManager.GetNetworkFilesPage(
                        searchText,
                        networkOffset,
                        networkTake
                    )

                MergeTables(result, networkPage)

            End If

        End If

        Return result

    End Function

    ' =========================================================
    ' RESULT TABLE
    ' =========================================================

    Private Function CreateResultTable() As DataTable

        Dim table As New DataTable()

        table.Columns.Add("Name", GetType(String))
        table.Columns.Add("Path", GetType(String))
        table.Columns.Add("Size", GetType(Long))
        table.Columns.Add("LastWriteTime", GetType(String))
        table.Columns.Add("IsDirectory", GetType(Boolean))

        Return table

    End Function

    ' =========================================================
    ' MERGE TABLES
    ' =========================================================

    Private Sub MergeTables(
        destination As DataTable,
        source As DataTable
    )

        If source Is Nothing Then Return

        For Each sourceRow As DataRow In source.Rows

            Dim newRow As DataRow = destination.NewRow()

            For Each column As DataColumn In destination.Columns

                If source.Columns.Contains(column.ColumnName) Then

                    If sourceRow.IsNull(column.ColumnName) Then

                        newRow(column.ColumnName) = DBNull.Value

                    Else

                        newRow(column.ColumnName) =
                            sourceRow(column.ColumnName)

                    End If

                End If

            Next

            destination.Rows.Add(newRow)

        Next

    End Sub

    ' =========================================================
    ' FILE SIZE FORMAT
    ' =========================================================

    Private Function FormatFileSize(size As Long) As String

        If size < 0 Then size = 0

        If size < 1024 Then
            Return size.ToString("N0") & " B"
        End If

        If size < 1024L * 1024L Then
            Return (size / 1024.0).ToString("N2") & " KB"
        End If

        If size < 1024L * 1024L * 1024L Then
            Return (size / (1024.0 * 1024.0)).ToString("N2") & " MB"
        End If

        Return (
            size / (1024.0 * 1024.0 * 1024.0)
        ).ToString("N2") & " GB"

    End Function

    ' =========================================================
    ' DOUBLE CLICK: OPEN FILE OR DIRECTORY
    ' =========================================================

    Private Sub dgvResults_CellDoubleClick(
        sender As Object,
        e As DataGridViewCellEventArgs
    )

        If IsClosing OrElse e.RowIndex < 0 Then Return

        OpenResultAtRow(e.RowIndex)

    End Sub

    ' =========================================================
    ' ADD NAS
    ' =========================================================

    Private Async Sub btnAddNas_Click(
        sender As Object,
        e As EventArgs
    ) Handles btnAddNas.Click

        If IsClosing Then Return

        If IsIndexingNetwork Then

            MessageBox.Show(
                "A network scan is already running."
            )

            Return

        End If

        Dim nasPath As String =
            txtNasAddress.Text.Trim()

        If String.IsNullOrWhiteSpace(nasPath) Then

            MessageBox.Show(
                "Please enter the NAS address."
            )

            Return

        End If

        Dim pathExists As Boolean = False

        Try

            pathExists =
                Await Task.Run(
                    Function()
                        Return Directory.Exists(nasPath)
                    End Function
                )

        Catch ex As Exception

            MessageBox.Show(
                "Error checking network path:" &
                Environment.NewLine &
                ex.Message
            )

            Return

        End Try

        If Not pathExists Then

            MessageBox.Show(
                "The network path is unavailable or does not exist."
            )

            Return

        End If

        Try

            Await Task.Run(
                Sub()
                    DatabaseManager.AddNetworkLocation(nasPath)
                End Sub
            )

        Catch ex As Exception

            MessageBox.Show(
                "Error registering network path:" &
                Environment.NewLine &
                ex.Message
            )

            Return

        End Try

        Try

            Dim alreadyIndexed As Boolean =
                Await Task.Run(
                    Function()
                        Return DatabaseManager.IsNetworkLocationIndexed(
                            nasPath
                        )
                    End Function
                )

            If alreadyIndexed Then

                MessageBox.Show(
                    "This network location has already been indexed."
                )

                SearchRequestId += 1
                Await RefreshResultsAsync()

                Return

            End If

        Catch ex As Exception

            MessageBox.Show(
                "Error checking network indexing status:" &
                Environment.NewLine &
                ex.Message
            )

            Return

        End Try

        IsIndexingNetwork = True
        btnAddNas.Enabled = False

        Dim cts As New CancellationTokenSource()
        NetworkIndexCancellation = cts

        Dim token As CancellationToken = cts.Token

        UpdateStatus("Scanning NAS...")

        Try

            Dim completed As Boolean =
                Await Task.Run(
                    Function()
                        Return ScanNetworkDirectory(nasPath, token)
                    End Function,
                    token
                )

            If token.IsCancellationRequested Then
                Return
            End If

            If completed Then

                Await Task.Run(
                    Sub()
                        DatabaseManager.MarkNetworkLocationIndexed(
                            nasPath
                        )
                    End Sub
                )

                UpdateStatus("NAS scan completed.")

            Else

                UpdateStatus(
                    "NAS scan incomplete. Some paths were inaccessible."
                )

                MessageBox.Show(
                    "The scan was incomplete. Some network folders may have been inaccessible." &
                    Environment.NewLine &
                    "Check the path and scan again."
                )

            End If

        Catch ex As OperationCanceledException

            UpdateStatus("NAS scan cancelled.")

        Catch ex As Exception

            UpdateStatus(
                "NAS scan error: " & ex.Message
            )

            MessageBox.Show(
                "NAS scan failed:" &
                Environment.NewLine &
                ex.Message
            )

        Finally

            IsIndexingNetwork = False

            If Not IsClosing AndAlso Not IsDisposed Then
                btnAddNas.Enabled = True
            End If

            If Object.ReferenceEquals(
                NetworkIndexCancellation,
                cts
            ) Then

                NetworkIndexCancellation = Nothing

            End If

            cts.Dispose()

        End Try

        If Not IsClosing AndAlso Not IsDisposed Then

            SearchRequestId += 1
            Await RefreshResultsAsync()

        End If

    End Sub

    ' =========================================================
    ' NAS DIRECTORY SCAN
    ' =========================================================

    Private Function ScanNetworkDirectory(
        rootPath As String,
        token As CancellationToken
    ) As Boolean

        Dim completed As Boolean = True

        Dim pendingDirectories As New Stack(Of String)()

        Dim batch As New List(Of MftEntry)(
            NAS_BATCH_SIZE
        )

        Dim scannedSinceUpdate As Integer = 0

        pendingDirectories.Push(rootPath)

        While pendingDirectories.Count > 0

            token.ThrowIfCancellationRequested()

            Dim currentDirectory As String =
                pendingDirectories.Pop()

            ' FILES

            Try

                For Each filePath As String In
                    Directory.EnumerateFiles(
                        currentDirectory,
                        "*",
                        SearchOption.TopDirectoryOnly
                    )

                    token.ThrowIfCancellationRequested()

                    Try

                        batch.Add(
                            New MftEntry With {
                                .Name = Path.GetFileName(filePath),
                                .FullPath = filePath,
                                .IsDirectory = False
                            }
                        )

                        scannedSinceUpdate += 1

                        If scannedSinceUpdate >= SCAN_COUNTER_UPDATE_INTERVAL Then

                            AddScannedObjects(scannedSinceUpdate)
                            scannedSinceUpdate = 0

                        End If

                        If batch.Count >= NAS_BATCH_SIZE Then

                            DatabaseManager.SaveNetworkEntries(batch)
                            batch.Clear()

                        End If

                    Catch

                        completed = False

                    End Try

                Next

            Catch ex As UnauthorizedAccessException

                completed = False

            Catch ex As IOException

                completed = False

            Catch ex As Exception

                completed = False

            End Try

            token.ThrowIfCancellationRequested()

            ' DIRECTORIES

            Try

                For Each directoryPath As String In
                    Directory.EnumerateDirectories(
                        currentDirectory,
                        "*",
                        SearchOption.TopDirectoryOnly
                    )

                    token.ThrowIfCancellationRequested()

                    Try

                        Dim attributes As FileAttributes =
                            File.GetAttributes(directoryPath)

                        Dim trimmedPath As String =
                            directoryPath.TrimEnd(
                                Path.DirectorySeparatorChar,
                                Path.AltDirectorySeparatorChar
                            )

                        Dim directoryName As String =
                            Path.GetFileName(trimmedPath)

                        If String.IsNullOrWhiteSpace(directoryName) Then
                            directoryName = trimmedPath
                        End If

                        batch.Add(
                            New MftEntry With {
                                .Name = directoryName,
                                .FullPath = directoryPath,
                                .IsDirectory = True
                            }
                        )

                        scannedSinceUpdate += 1

                        If scannedSinceUpdate >= SCAN_COUNTER_UPDATE_INTERVAL Then

                            AddScannedObjects(scannedSinceUpdate)
                            scannedSinceUpdate = 0

                        End If

                        If batch.Count >= NAS_BATCH_SIZE Then

                            DatabaseManager.SaveNetworkEntries(batch)
                            batch.Clear()

                        End If

                        If (attributes And FileAttributes.ReparsePoint) = 0 Then
                            pendingDirectories.Push(directoryPath)
                        End If

                    Catch ex As UnauthorizedAccessException

                        completed = False

                    Catch ex As IOException

                        completed = False

                    Catch ex As Exception

                        completed = False

                    End Try

                Next

            Catch ex As UnauthorizedAccessException

                completed = False

            Catch ex As IOException

                completed = False

            Catch ex As Exception

                completed = False

            End Try

        End While

        token.ThrowIfCancellationRequested()

        If batch.Count > 0 Then

            DatabaseManager.SaveNetworkEntries(batch)
            batch.Clear()

        End If

        If scannedSinceUpdate > 0 Then

            AddScannedObjects(scannedSinceUpdate)
            scannedSinceUpdate = 0

        End If

        Return completed

    End Function

    ' =========================================================
    ' FORM CLOSING
    ' =========================================================

    Private Sub Form1_FormClosing(
        sender As Object,
        e As FormClosingEventArgs
    ) Handles MyBase.FormClosing

        IsClosing = True

        SearchTimer.Stop()

        If LocalIndexCancellation IsNot Nothing Then
            LocalIndexCancellation.Cancel()
        End If

        If NetworkIndexCancellation IsNot Nothing Then
            NetworkIndexCancellation.Cancel()
        End If

        If ResultContextMenu IsNot Nothing Then
            ResultContextMenu.Dispose()
            ResultContextMenu = Nothing
        End If

        SyncLock IconCacheLock

            For Each cachedImage As Image In IconCache.Values
                If cachedImage IsNot Nothing Then cachedImage.Dispose()
            Next

            IconCache.Clear()
            PendingIconLoads.Clear()
            IconCacheOrder.Clear()

        End SyncLock

        If DefaultFileIcon IsNot Nothing Then
            DefaultFileIcon.Dispose()
        End If

    End Sub

End Class
