Imports System.IO
Imports Xunit

Public Class ModelRelocationTests
    ''' <summary>在 root 建一個「已安裝」的假模型（檔案內容與安裝紀錄一致）。</summary>
    Private Shared Function InstallFake(root As String, shipped As String, commit As String, content As Byte()) As ModelManager
        Dim mgr As New ModelManager(root, New FakeHub(New FakeDownloadHandler()), shipped)
        Dim m = mgr.GetManifest("toon")
        Dim dir = mgr.ModelDirectory(m)
        Directory.CreateDirectory(Path.Combine(dir, "onnx"))
        File.WriteAllBytes(Path.Combine(dir, "onnx", "model.onnx"), content)
        mgr.SaveState(New ModelInstallState With {.ModelId = "toon", .Repo = "owner/toon", .Commit = commit, .InstalledUtc = DateTime.UtcNow,
            .Files = New List(Of InstalledFile) From {New InstalledFile With {.HubPath = "onnx/model.onnx", .LocalPath = Path.Combine("onnx", "model.onnx"), .Role = "model", .Size = content.Length, .Verified = True}}})
        Return mgr
    End Function

    Private Shared Function Shipped(root As String) As String
        Return ModelManagerTests.WriteManifest(Path.Combine(root, "shipped"))
    End Function

    <Fact>
    Public Sub Move_CopiesWithSameStructure_AndRemovesSource()
        Dim root = TestHelpers.TempDir()
        Dim sh = Shipped(root)
        Dim src = InstallFake(Path.Combine(root, "old"), sh, "aaaa1111", {1, 2, 3, 4, 5})
        Dim target = Path.Combine(root, "D_AI")
        Dim plan = ModelRelocation.Plan(src, target)
        Assert.Empty(plan.Blockers)
        Assert.Equal(RelocationAction.Move, plan.Items.Single().Action)
        ModelRelocation.Execute(src, plan, ConflictResolution.Cancel, Nothing, Nothing)
        ' 新位置：相同結構、安裝紀錄有效。
        Dim moved As New ModelManager(target, New FakeHub(New FakeDownloadHandler()), sh)
        Assert.True(moved.GetStatus("toon").IsInstalled)
        Assert.Equal(Path.Combine(target, "segmentation", "toon", "onnx", "model.onnx"), moved.PrimaryModelPath("toon"))
        Assert.Equal("aaaa1111", moved.LoadState("toon").Commit)
        ' 原位置已清掉。
        Assert.False(src.GetStatus("toon").IsInstalled)
        Assert.False(Directory.Exists(src.ModelDirectory(src.GetManifest("toon"))))
    End Sub

    <Fact>
    Public Sub DifferentVersionAtTarget_IsConflict_AndCancelChangesNothing()
        Dim root = TestHelpers.TempDir()
        Dim sh = Shipped(root)
        Dim src = InstallFake(Path.Combine(root, "old"), sh, "aaaa1111", {1, 2, 3})
        Dim target = Path.Combine(root, "D_AI")
        InstallFake(target, sh, "bbbb2222", {9, 9, 9, 9})
        Dim plan = ModelRelocation.Plan(src, target)
        Dim c = plan.Conflicts.Single()
        Assert.Contains("aaaa1111", c.Detail)
        Assert.Contains("bbbb2222", c.Detail)
        Assert.Contains("版本衝突", plan.Describe())
        Assert.Throws(Of InvalidOperationException)(Sub() ModelRelocation.Execute(src, plan, ConflictResolution.Cancel, Nothing, Nothing))
        Assert.True(src.GetStatus("toon").IsInstalled)
        Dim t As New ModelManager(target, New FakeHub(New FakeDownloadHandler()), sh)
        Assert.Equal("bbbb2222", t.LoadState("toon").Commit)
    End Sub

    <Fact>
    Public Sub Conflict_KeepTarget_LeavesBothUntouched()
        Dim root = TestHelpers.TempDir()
        Dim sh = Shipped(root)
        Dim src = InstallFake(Path.Combine(root, "old"), sh, "aaaa1111", {1, 2, 3})
        Dim target = Path.Combine(root, "D_AI")
        InstallFake(target, sh, "bbbb2222", {9, 9, 9, 9})
        ModelRelocation.Execute(src, ModelRelocation.Plan(src, target), ConflictResolution.KeepTarget, Nothing, Nothing)
        Assert.True(src.GetStatus("toon").IsInstalled) ' 原位置不搬也不刪
        Dim t As New ModelManager(target, New FakeHub(New FakeDownloadHandler()), sh)
        Assert.Equal("bbbb2222", t.LoadState("toon").Commit)
    End Sub

    <Fact>
    Public Sub Conflict_Overwrite_ReplacesTargetVersion()
        Dim root = TestHelpers.TempDir()
        Dim sh = Shipped(root)
        Dim src = InstallFake(Path.Combine(root, "old"), sh, "aaaa1111", {1, 2, 3})
        Dim target = Path.Combine(root, "D_AI")
        InstallFake(target, sh, "bbbb2222", {9, 9, 9, 9})
        ModelRelocation.Execute(src, ModelRelocation.Plan(src, target), ConflictResolution.OverwriteTarget, Nothing, Nothing)
        Dim t As New ModelManager(target, New FakeHub(New FakeDownloadHandler()), sh)
        Assert.Equal("aaaa1111", t.LoadState("toon").Commit)
        Assert.True(t.GetStatus("toon").IsInstalled)
        TestHelpers.SameSeq(New Byte() {1, 2, 3}, File.ReadAllBytes(t.PrimaryModelPath("toon")))
        Assert.Empty(Directory.GetDirectories(Path.Combine(target, "segmentation"), "*.old-*"))
        Assert.False(src.GetStatus("toon").IsInstalled)
    End Sub

    <Fact>
    Public Sub SameVersionAtTarget_NoCopy_RemovesDuplicate()
        Dim root = TestHelpers.TempDir()
        Dim sh = Shipped(root)
        Dim src = InstallFake(Path.Combine(root, "old"), sh, "aaaa1111", {1, 2, 3})
        Dim target = Path.Combine(root, "D_AI")
        InstallFake(target, sh, "aaaa1111", {1, 2, 3})
        Dim plan = ModelRelocation.Plan(src, target)
        Assert.Equal(RelocationAction.AlreadyPresent, plan.Items.Single().Action)
        Assert.Equal(0L, plan.BytesToCopy)
        ModelRelocation.Execute(src, plan, ConflictResolution.Cancel, Nothing, Nothing)
        Assert.False(src.GetStatus("toon").IsInstalled)
        Assert.True(New ModelManager(target, New FakeHub(New FakeDownloadHandler()), sh).GetStatus("toon").IsInstalled)
    End Sub

    <Fact>
    Public Sub NestedOrSameFolder_IsBlocked()
        Dim root = TestHelpers.TempDir()
        Dim sh = Shipped(root)
        Dim src = InstallFake(Path.Combine(root, "old"), sh, "aaaa1111", {1})
        Assert.NotEmpty(ModelRelocation.Plan(src, Path.Combine(root, "old")).Blockers)
        Assert.NotEmpty(ModelRelocation.Plan(src, Path.Combine(root, "old", "inner")).Blockers)
        Assert.Throws(Of InvalidOperationException)(Sub() ModelRelocation.Execute(src, ModelRelocation.Plan(src, Path.Combine(root, "old", "inner")), ConflictResolution.KeepTarget, Nothing, Nothing))
    End Sub

    <Fact>
    Public Sub ResolveRoot_SettingWinsOverEnvironment()
        Dim old = Environment.GetEnvironmentVariable(ModelRelocation.EnvironmentVariable)
        Try
            Environment.SetEnvironmentVariable(ModelRelocation.EnvironmentVariable, Path.Combine(Path.GetTempPath(), "env-models"))
            Assert.Equal(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "set-models")), ModelRelocation.ResolveRoot(Path.Combine(Path.GetTempPath(), "set-models")))
            Assert.Equal(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "env-models")), ModelRelocation.ResolveRoot(""))
        Finally
            Environment.SetEnvironmentVariable(ModelRelocation.EnvironmentVariable, old)
        End Try
    End Sub
End Class
