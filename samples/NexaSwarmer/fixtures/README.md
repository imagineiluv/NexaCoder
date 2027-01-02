# Native dashboard layout fixture

This standalone .NET Framework 4.8 STA executable loads the actual compiled WPF
application resources and MainWindow, measures and arranges it without Show(),
then checks controls and projections against a synthetic local job snapshot.
It does not start a server, invoke a model, send HTTP traffic, or attach equipment.

Compile DashboardFixture.cs with Visual Studio Roslyn csc.exe referencing the
built NexaSwarmer.Desktop.exe, NexaSwarmer.Core.dll, and .NET Framework 4.8
PresentationFramework, PresentationCore, WindowsBase and System.Xaml reference
assemblies. Emit DashboardFixture.exe into the desktop Release bin directory.
Use a disposable NEXASWARMER_DATA_DIR. Run the console executable and require
exit code 0 and every PASS line. This complements DashboardProjectionTests; it
does not claim screenshot appearance or actual live server compatibility.
## V3 operations fixture
OperationsFixture.cs uses the same hidden STA method and a dispatcher
synchronization context. Compile with Desktop.exe/Core.dll and the same
framework references plus System.Net.Http.dll. It injects a synthetic HTTP
transport delegate (no real server, no model, no equipment, no run/enable
requests), creates a typed draft, checks versioned save and disabled schedule
request, validates occurrence view, default provenance and incomplete sample
disclosure. The fixture does not certify integrated endpoint behavior.