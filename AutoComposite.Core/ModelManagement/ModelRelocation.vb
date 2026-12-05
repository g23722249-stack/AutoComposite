Imports System.IO
Imports System.Text.Json

''' <summary>搬移一個模型時的判斷結果。</summary>
Public Enum RelocationAction
    ''' <summary>目標沒有這個模型：複製過去，完成後刪除原位置。</summary>
    Move
    ''' <summary>目標已有同一個 commit、同樣的檔案：不用複製，完成後刪除原位置的重複檔。</summary>
    AlreadyPresent
    ''' <summary>目標已有不同版本（commit、變體或檔案不同），或有來源不明的檔案：要使用者決定。</summary>
    Conflict
    ''' <summary>原位置的檔案不完整（遺失或大小不符）：不搬，請在新位置重新下載。</summary>
    SourceIncomplete
End Enum

''' <summary>一個模型的搬移項目。</summary>
Public NotInheritable Class RelocationItem
    Public Property ModelId As String = ""
    Public Property ModelName As String = ""
    Public Property Action As RelocationAction
    Public Property SourceState As ModelInstallState
    ''' <summary>目標位置的安裝狀態（沒有時為 Nothing）。</summary>
    Public Property TargetState As ModelInstallState
    Public Property Bytes As Long
    ''' <summary>給使用者看的說明（衝突時寫明兩邊的版本）。</summary>
    Public Property Detail As String = ""
End Class

''' <summary>發生衝突時的處理方式（預設取消，不做任何變更）。</summary>
Public Enum ConflictResolution
    Cancel
    ''' <summary>保留目標位置的版本；原位置的這個模型不搬也不刪。</summary>
    KeepTarget
    ''' <summary>用原位置的版本覆蓋目標。</summary>
    OverwriteTarget
End Enum

''' <summary>搬移計畫：先列出每個模型要做什麼、有沒有衝突，使用者確認後才執行。</summary>
Public NotInheritable Class RelocationPlan
    Public Property SourceRoot As String = ""
    Public Property TargetRoot As String = ""
    Public Property Items As New List(Of RelocationItem)()
    ''' <summary>模型資料夾根目錄裡使用者自訂的模型清單（manifests\*.json，不含 .state.json），一併搬移。</summary>
    Public Property CustomManifests As New List(Of String)()
    ''' <summary>未完成的下載（.part）：不搬，留在原位置。</summary>
    Public Property PartialDownloads As New List(Of String)()
    ''' <summary>無法搬移的原因（目標在來源裡面、空間不足、無法寫入…）；有內容時不能執行。</summary>
    Public Property Blockers As New List(Of String)()

    Public ReadOnly Property Conflicts As List(Of RelocationItem)
        Get
            Return Items.Where(Function(i) i.Action = RelocationAction.Conflict).ToList()
        End Get
    End Property

    Public ReadOnly Property BytesToCopy As Long
        Get
            Return Items.Where(Function(i) i.Action = RelocationAction.Move OrElse i.Action = RelocationAction.Conflict).Sum(Function(i) i.Bytes)
        End Get
    End Property

    ''' <summary>給使用者看的摘要。</summary>
    Public Function Describe() As String
        Dim nl = Environment.NewLine
        Dim sb As New Text.StringBuilder()
        sb.Append($"從：{SourceRoot}{nl}到：{TargetRoot}{nl}{nl}")
        If Items.Count = 0 Then sb.Append($"原位置沒有已安裝的模型，只會改用新位置。{nl}")
        For Each i In Items
            Dim what As String
            Select Case i.Action
                Case RelocationAction.Move : what = $"搬移（{i.Bytes / 1048576.0:0} MB）"
                Case RelocationAction.AlreadyPresent : what = "新位置已有相同版本，不用複製"
                Case RelocationAction.Conflict : what = "⚠ 版本衝突"
                Case Else : what = "原位置檔案不完整，不搬（請在新位置重新下載）"
            End Select
            sb.Append($"・{i.ModelName}：{what}{nl}")
            If Not String.IsNullOrEmpty(i.Detail) Then sb.Append($"　{i.Detail.Replace(nl, nl & "　")}{nl}")
        Next
        If CustomManifests.Count > 0 Then sb.Append($"・自訂模型清單 {CustomManifests.Count} 個：一併搬移{nl}")
        If PartialDownloads.Count > 0 Then sb.Append($"・未完成的下載 {PartialDownloads.Count} 個：留在原位置，不搬{nl}")
        For Each b In Blockers
            sb.Append($"✖ {b}{nl}")
        Next
        Return sb.ToString()
    End Function
End Class

''' <summary>
''' 模型資料夾的設定與搬移。
''' 位置優先順序：設定值 → 環境變數 AUTOCOMPOSITE_MODELS → 預設（程式資料夾的 Models\）。
''' 搬移時新位置沿用相同結構（manifests\、segmentation\&lt;模型&gt;\…），安裝狀態裡記的是相對路徑，所以整個搬過去仍然有效。
''' 先建立計畫：目標已有同一模型的不同版本時列為衝突，交給使用者決定，絕不默默覆蓋。
''' 執行時先全部複製並核對大小，成功後才刪除原位置；任何一步失敗，原位置保持完整。
''' </summary>
Public NotInheritable Class ModelRelocation
    Private Sub New()
    End Sub

    Public Const EnvironmentVariable As String = "AUTOCOMPOSITE_MODELS"

    ''' <summary>實際使用的模型資料夾。</summary>
    Public Shared Function ResolveRoot(configured As String) As String
        If Not String.IsNullOrWhiteSpace(configured) Then Return Path.GetFullPath(configured)
        Dim env = Environment.GetEnvironmentVariable(EnvironmentVariable)
        If Not String.IsNullOrWhiteSpace(env) Then Return Path.GetFullPath(env)
        Return ModelManager.DefaultRoot()
    End Function

    ''' <summary>建立搬移計畫（只讀取，不改動任何檔案）。</summary>
    Public Shared Function Plan(source As ModelManager, targetRoot As String) As RelocationPlan
        Dim target = Path.GetFullPath(targetRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        Dim src = source.RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        Dim result As New RelocationPlan With {.SourceRoot = src, .TargetRoot = target}
        Dim cmp = If(OperatingSystem.IsWindows(), StringComparison.OrdinalIgnoreCase, StringComparison.Ordinal)
        If String.Equals(src, target, cmp) Then
            result.Blockers.Add("新位置和目前位置相同。")
            Return result
        End If
        If (target & Path.DirectorySeparatorChar).StartsWith(src & Path.DirectorySeparatorChar, cmp) Then result.Blockers.Add("新位置在目前模型資料夾裡面，請選其他資料夾。")
        If (src & Path.DirectorySeparatorChar).StartsWith(target & Path.DirectorySeparatorChar, cmp) Then result.Blockers.Add("目前的模型資料夾在新位置裡面，請選其他資料夾。")

        For Each m In source.Manifests.OrderBy(Function(x) x.Name)
            Dim st = source.GetStatus(m.Id)
            If st.State Is Nothing OrElse Not st.State.InstalledUtc.HasValue Then Continue For
            Dim item As New RelocationItem With {.ModelId = m.Id, .ModelName = m.Name, .SourceState = st.State, .Bytes = st.State.Files.Sum(Function(f) f.Size)}
            Dim relDir = Path.GetRelativePath(src, source.ModelDirectory(m))
            Dim targetDir = Path.Combine(target, relDir)
            item.TargetState = ReadState(Path.Combine(target, "manifests", Path.GetFileName(StatePathName(m.Id))))
            If st.Status <> ModelInstallStatus.Installed Then
                item.Action = RelocationAction.SourceIncomplete
                item.Detail = String.Join("；", st.Problems)
            ElseIf item.TargetState IsNot Nothing Then
                If SameVersion(item.SourceState, item.TargetState) AndAlso FilesPresent(targetDir, item.TargetState) Then
                    item.Action = RelocationAction.AlreadyPresent
                Else
                    item.Action = RelocationAction.Conflict
                    item.Detail = $"目前位置：commit {ShortCommit(item.SourceState.Commit)}、版本 {VariantName(item.SourceState)}、{item.SourceState.Files.Count} 個檔案{Environment.NewLine}" &
                                  $"新位置　：commit {ShortCommit(item.TargetState.Commit)}、版本 {VariantName(item.TargetState)}、{item.TargetState.Files.Count} 個檔案" &
                                  If(FilesPresent(targetDir, item.TargetState), "", "（新位置的檔案不完整）")
                End If
            ElseIf Directory.Exists(targetDir) AndAlso Directory.EnumerateFileSystemEntries(targetDir).Any() Then
                item.Action = RelocationAction.Conflict
                item.Detail = $"新位置的 {relDir} 已有檔案，但沒有安裝紀錄，無法判斷版本。"
            Else
                item.Action = RelocationAction.Move
            End If
            result.Items.Add(item)
        Next

        If Directory.Exists(source.ManifestsDirectory) Then
            For Each f In Directory.GetFiles(source.ManifestsDirectory, "*.json")
                If f.EndsWith(".state.json", StringComparison.OrdinalIgnoreCase) Then Continue For
                result.CustomManifests.Add(f)
                If File.Exists(Path.Combine(target, "manifests", Path.GetFileName(f))) Then
                    result.Blockers.Add($"新位置已有同名的模型清單 {Path.GetFileName(f)}。")
                End If
            Next
        End If
        If Directory.Exists(src) Then
            result.PartialDownloads.AddRange(Directory.EnumerateFiles(src, "*.part", SearchOption.AllDirectories))
        End If

        ' 空間與寫入權限。
        Try
            Directory.CreateDirectory(target)
            Dim probe = Path.Combine(target, ".write-test")
            File.WriteAllText(probe, "")
            File.Delete(probe)
            Dim drive As New DriveInfo(Path.GetPathRoot(target))
            Dim need = CLng(result.BytesToCopy * 1.05)
            If drive.IsReady AndAlso drive.AvailableFreeSpace < need Then
                result.Blockers.Add($"{drive.Name} 剩餘空間 {drive.AvailableFreeSpace / 1073741824.0:0.0} GB，搬移需要約 {need / 1073741824.0:0.0} GB。")
            End If
        Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is UnauthorizedAccessException OrElse TypeOf ex Is ArgumentException
            result.Blockers.Add($"無法寫入新位置：{ex.Message}")
        End Try
        Return result
    End Function

    ''' <summary>
    ''' 依計畫搬移。有衝突時必須指定 resolution（Cancel 會丟出例外，不做任何變更）。
    ''' 先複製並核對大小、寫入新位置的安裝狀態，全部成功後才刪除原位置的檔案。
    ''' </summary>
    Public Shared Sub Execute(source As ModelManager, plan As RelocationPlan, resolution As ConflictResolution, progress As IProgress(Of DownloadProgress), cancel As Threading.CancellationToken)
        If plan.Blockers.Count > 0 Then Throw New InvalidOperationException(String.Join(Environment.NewLine, plan.Blockers))
        If plan.Conflicts.Count > 0 AndAlso resolution = ConflictResolution.Cancel Then
            Throw New InvalidOperationException("有版本衝突，請先決定要保留新位置的版本還是覆蓋。")
        End If
        Dim target = plan.TargetRoot
        Dim targetManifests = Path.Combine(target, "manifests")
        Directory.CreateDirectory(targetManifests)
        Dim copyItems = plan.Items.Where(Function(i) i.Action = RelocationAction.Move OrElse (i.Action = RelocationAction.Conflict AndAlso resolution = ConflictResolution.OverwriteTarget)).ToList()
        Dim total = copyItems.Sum(Function(i) i.Bytes), done = 0L
        Dim fileCount = copyItems.Sum(Function(i) i.SourceState.Files.Count), fileIndex = 0
        Dim copied As New List(Of String)()

        Try
            For Each item In copyItems
                Dim m = source.GetManifest(item.ModelId)
                Dim srcDir = source.ModelDirectory(m)
                Dim dstDir = Path.Combine(target, Path.GetRelativePath(plan.SourceRoot, srcDir))
                If item.Action = RelocationAction.Conflict AndAlso Directory.Exists(dstDir) Then
                    ' 覆蓋：先把新位置的舊版改名保留，全部成功後才刪除。
                    Dim backup = dstDir & ".old-" & DateTime.Now.ToString("yyyyMMddHHmmss")
                    Directory.Move(dstDir, backup)
                    copied.Add("backup:" & backup & "|" & dstDir)
                End If
                For Each f In item.SourceState.Files
                    cancel.ThrowIfCancellationRequested()
                    Dim from = Path.Combine(srcDir, f.LocalPath), [to] = Path.Combine(dstDir, f.LocalPath)
                    Directory.CreateDirectory(Path.GetDirectoryName([to]))
                    Dim tmp = [to] & ".moving"
                    Dim baseDone = done, idx = fileIndex
                    CopyWithProgress(from, tmp, Sub(n) progress?.Report(New DownloadProgress With {
                        .FileName = f.LocalPath, .FileIndex = idx, .FileCount = fileCount, .BytesDone = n, .BytesTotal = f.Size,
                        .OverallDone = baseDone + n, .OverallTotal = total, .Message = $"搬移 {item.ModelName}"}), cancel)
                    If f.Size > 0 AndAlso New FileInfo(tmp).Length <> f.Size Then
                        File.Delete(tmp)
                        Throw New IOException($"{f.LocalPath} 複製後大小不符，已停止搬移，原位置未變更。")
                    End If
                    File.Move(tmp, [to], True)
                    copied.Add([to])
                    done += f.Size
                    fileIndex += 1
                Next
                WriteState(Path.Combine(targetManifests, Path.GetFileName(StatePathName(item.ModelId))), item.SourceState)
            Next
            For Each f In plan.CustomManifests
                Dim dst = Path.Combine(targetManifests, Path.GetFileName(f))
                File.Copy(f, dst, False)
                copied.Add(dst)
            Next
        Catch
            ' 失敗或取消：刪掉這次複製到新位置的檔案，還原被改名的舊版；原位置完全沒動。
            For Each c In copied.AsEnumerable().Reverse()
                Try
                    If c.StartsWith("backup:", StringComparison.Ordinal) Then
                        Dim parts = c.Substring(7).Split("|"c)
                        If Directory.Exists(parts(1)) Then Directory.Delete(parts(1), True)
                        Directory.Move(parts(0), parts(1))
                    ElseIf File.Exists(c) Then
                        File.Delete(c)
                    End If
                Catch ex As IOException
                    AppLog.Warn($"還原搬移失敗的檔案時出錯：{c}：{ex.Message}")
                End Try
            Next
            Throw
        End Try

        ' 全部成功：刪除新位置的舊版備份，以及原位置已搬走（或新位置已有相同版本）的模型。
        For Each c In copied.Where(Function(x) x.StartsWith("backup:", StringComparison.Ordinal))
            TryDeleteDirectory(c.Substring(7).Split("|"c)(0))
        Next
        For Each item In plan.Items.Where(Function(i) i.Action = RelocationAction.AlreadyPresent OrElse copyItems.Contains(i))
            Dim m = source.GetManifest(item.ModelId)
            TryDeleteDirectory(source.ModelDirectory(m))
            TryDeleteFile(Path.Combine(source.ManifestsDirectory, Path.GetFileName(StatePathName(item.ModelId))))
        Next
        For Each f In plan.CustomManifests
            TryDeleteFile(f)
        Next
        AppLog.Info($"模型資料夾已從 {plan.SourceRoot} 搬到 {plan.TargetRoot}：搬移 {copyItems.Count} 個、" &
                    $"新位置已有 {plan.Items.Where(Function(i) i.Action = RelocationAction.AlreadyPresent).Count()} 個、" &
                    $"保留新位置版本 {If(resolution = ConflictResolution.KeepTarget, plan.Conflicts.Count, 0)} 個。")
    End Sub

    Private Shared Sub CopyWithProgress(from As String, [to] As String, report As Action(Of Long), cancel As Threading.CancellationToken)
        Using src As New FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20)
            Using dst As New FileStream([to], FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20)
                Dim buf((1 << 20) - 1) As Byte
                Dim n As Integer, total = 0L, last = 0L
                Do
                    cancel.ThrowIfCancellationRequested()
                    n = src.Read(buf, 0, buf.Length)
                    If n <= 0 Then Exit Do
                    dst.Write(buf, 0, n)
                    total += n
                    If total - last >= 16 << 20 Then report(total) : last = total
                Loop
                report(total)
            End Using
        End Using
    End Sub

    Private Shared Function StatePathName(id As String) As String
        Dim invalid = Path.GetInvalidFileNameChars()
        Return New String(id.Select(Function(c) If(invalid.Contains(c) OrElse c = "/"c OrElse c = "\"c, "_"c, c)).ToArray()) & ".state.json"
    End Function

    Private Shared Function ReadState(path As String) As ModelInstallState
        If Not File.Exists(path) Then Return Nothing
        Try
            Return JsonSerializer.Deserialize(Of ModelInstallState)(File.ReadAllText(path), ModelManifest.JsonOptions)
        Catch ex As JsonException
            Return New ModelInstallState With {.LastError = "安裝紀錄損壞"}
        End Try
    End Function

    Private Shared Sub WriteState(path As String, st As ModelInstallState)
        File.WriteAllText(path & ".tmp", JsonSerializer.Serialize(st, ModelManifest.JsonOptions))
        File.Move(path & ".tmp", path, True)
    End Sub

    Private Shared Function SameVersion(a As ModelInstallState, b As ModelInstallState) As Boolean
        If Not String.Equals(a.Commit, b.Commit, StringComparison.OrdinalIgnoreCase) OrElse a.VariantId <> b.VariantId Then Return False
        If a.Files.Count <> b.Files.Count Then Return False
        Dim bf = b.Files.ToDictionary(Function(f) f.LocalPath, StringComparer.OrdinalIgnoreCase)
        For Each f In a.Files
            Dim o As InstalledFile = Nothing
            If Not bf.TryGetValue(f.LocalPath, o) OrElse o.Size <> f.Size OrElse Not String.Equals(o.Sha256, f.Sha256, StringComparison.OrdinalIgnoreCase) Then Return False
        Next
        Return True
    End Function

    Private Shared Function FilesPresent(dir As String, st As ModelInstallState) As Boolean
        Return st.Files.Count > 0 AndAlso st.Files.All(Function(f)
                                                           Dim p = Path.Combine(dir, f.LocalPath)
                                                           Return File.Exists(p) AndAlso (f.Size <= 0 OrElse New FileInfo(p).Length = f.Size)
                                                       End Function)
    End Function

    Private Shared Function ShortCommit(commit As String) As String
        If String.IsNullOrEmpty(commit) Then Return "（不明）"
        Return commit.Substring(0, Math.Min(8, commit.Length))
    End Function

    Private Shared Function VariantName(st As ModelInstallState) As String
        Return If(String.IsNullOrEmpty(st.VariantId), "預設", st.VariantId)
    End Function

    Private Shared Sub TryDeleteDirectory(p As String)
        Try
            If Directory.Exists(p) Then Directory.Delete(p, True)
        Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is UnauthorizedAccessException
            AppLog.Warn($"無法刪除舊位置 {p}（可以之後手動刪除）：{ex.Message}")
        End Try
    End Sub

    Private Shared Sub TryDeleteFile(p As String)
        Try
            If File.Exists(p) Then File.Delete(p)
        Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is UnauthorizedAccessException
            AppLog.Warn($"無法刪除 {p}：{ex.Message}")
        End Try
    End Sub
End Class
