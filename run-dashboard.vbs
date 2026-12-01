Set fso = CreateObject("Scripting.FileSystemObject")
Set shell = CreateObject("WScript.Shell")
' Native .NET Core dashboard (WinForms) - replaces the Electron UI.
rootDir = fso.GetParentFolderName(WScript.ScriptFullName)
exePath = fso.BuildPath(rootDir, "dotnet\PolymarketDashboardWin\bin\Release\net8.0-windows\PolymarketDashboard.exe")
If fso.FileExists(exePath) Then
    shell.Run """" & exePath & """", 1, False
Else
    MsgBox "Dashboard not built. Run: dotnet build dotnet\PolymarketDashboardWin -c Release", 48, "PolymarketBot"
End If
