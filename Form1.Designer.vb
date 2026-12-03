<Global.Microsoft.VisualBasic.CompilerServices.DesignerGenerated()>
Partial Class Form1
    Inherits System.Windows.Forms.Form

    'Form overrides dispose to clean up the component list.
    <System.Diagnostics.DebuggerNonUserCode()>
    Protected Overrides Sub Dispose(disposing As Boolean)
        Try
            If disposing AndAlso components IsNot Nothing Then
                components.Dispose()
            End If
        Finally
            MyBase.Dispose(disposing)
        End Try
    End Sub

    'Required by the Windows Form Designer
    Private components As System.ComponentModel.IContainer

    'NOTE: The following procedure is required by the Windows Form Designer
    'It can be modified using the Windows Form Designer.  
    'Do not modify it using the code editor.
    <System.Diagnostics.DebuggerStepThrough()>
    Private Sub InitializeComponent()
        Dim resources As System.ComponentModel.ComponentResourceManager = New System.ComponentModel.ComponentResourceManager(GetType(Form1))
        lblStatus = New Label()
        txtSearch = New TextBox()
        dgvResults = New DataGridView()
        txtNasAddress = New TextBox()
        btnAddNas = New Button()
        lblScannedCount = New Label()
        CType(dgvResults, ComponentModel.ISupportInitialize).BeginInit()
        SuspendLayout()
        ' 
        ' lblStatus
        ' 
        lblStatus.AutoSize = True
        lblStatus.Location = New Point(211, 1398)
        lblStatus.Name = "lblStatus"
        lblStatus.Size = New Size(79, 25)
        lblStatus.TabIndex = 0
        lblStatus.Text = "lblStatus"
        ' 
        ' txtSearch
        ' 
        txtSearch.Location = New Point(2, 37)
        txtSearch.Name = "txtSearch"
        txtSearch.Size = New Size(2336, 31)
        txtSearch.TabIndex = 1
        ' 
        ' dgvResults
        ' 
        dgvResults.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
        dgvResults.Location = New Point(2, 73)
        dgvResults.Name = "dgvResults"
        dgvResults.RowHeadersWidth = 62
        dgvResults.Size = New Size(2336, 1236)
        dgvResults.TabIndex = 2
        ' 
        ' txtNasAddress
        ' 
        txtNasAddress.Location = New Point(903, 1352)
        txtNasAddress.Name = "txtNasAddress"
        txtNasAddress.Size = New Size(205, 31)
        txtNasAddress.TabIndex = 3
        ' 
        ' btnAddNas
        ' 
        btnAddNas.Location = New Point(678, 1352)
        btnAddNas.Name = "btnAddNas"
        btnAddNas.Size = New Size(174, 35)
        btnAddNas.TabIndex = 4
        btnAddNas.Text = "add dr network"
        btnAddNas.UseVisualStyleBackColor = True
        ' 
        ' lblScannedCount
        ' 
        lblScannedCount.AutoSize = True
        lblScannedCount.Location = New Point(211, 1423)
        lblScannedCount.Name = "lblScannedCount"
        lblScannedCount.Size = New Size(0, 25)
        lblScannedCount.TabIndex = 5
        ' 
        ' Form1
        ' 
        AutoScaleDimensions = New SizeF(10F, 25F)
        AutoScaleMode = AutoScaleMode.Font
        AutoSize = True
        ClientSize = New Size(2368, 1449)
        Controls.Add(lblScannedCount)
        Controls.Add(btnAddNas)
        Controls.Add(txtNasAddress)
        Controls.Add(dgvResults)
        Controls.Add(txtSearch)
        Controls.Add(lblStatus)
        Icon = CType(resources.GetObject("$this.Icon"), Icon)
        Name = "Form1"
        Text = "FastFind"
        CType(dgvResults, ComponentModel.ISupportInitialize).EndInit()
        ResumeLayout(False)
        PerformLayout()
    End Sub

    Friend WithEvents lblStatus As Label
    Friend WithEvents txtSearch As TextBox
    Friend WithEvents dgvResults As DataGridView
    Friend WithEvents txtNasAddress As TextBox
    Friend WithEvents btnAddNas As Button
    Friend WithEvents lblScannedCount As Label



End Class
