## V3 operations fixture
OperationsFixture.cs uses the same hidden STA method and a dispatcher
synchronization context. Compile with Desktop.exe/Core.dll and the same
framework references plus System.Net.Http.dll. It injects a synthetic HTTP
transport delegate (no real server, no model, no equipment, no run/enable
requests), creates a typed draft, checks versioned save and disabled schedule
request, validates occurrence view, default provenance and incomplete sample
disclosure. The fixture does not certify integrated endpoint behavior.