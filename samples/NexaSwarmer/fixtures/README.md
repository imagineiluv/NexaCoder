# Native dashboard layout fixture

This standalone .NET Framework 4.8 STA executable loads the actual compiled WPF
application resources and MainWindow, measures and arranges it without Show(),
then checks controls and projections against a synthetic local job snapshot.
It does not start a server, invoke a model, send HTTP traffic, or attach equipment.

Compile DashboardFixture.cs with Visual Studio Roslyn csc.exe referencing the
built NexaSwarmer.Desktop.exe, NexaSwarmer.Core.dll, and .NET Framework 4.8
PresentationFramework, PresentationCore, WindowsBase, System.Xaml and System.Net.Http reference
assemblies. Emit DashboardFixture.exe into the desktop Release bin directory.
Use a disposable NEXASWARMER_DATA_DIR. Run the console executable and require
exit code 0 and every PASS line. This complements DashboardProjectionTests; it
does not claim screenshot appearance or actual live server compatibility.


V4 DashboardFixture uses a synthetic transport and dispatcher context to exercise compact pages, global counts, selected full detail, stale-response fencing, and minimum/normal layout. It does not execute live HTTP or any mutation.