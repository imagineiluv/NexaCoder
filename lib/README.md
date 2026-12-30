# lib: 소스 대신 넣은 DLL

데스크톱 앱의 화면은 NexaFramework.Design.Wpf로 만듭니다. NexaFramework는 비공개 저장소이고 NuGet에도 없습니다. 그래서 이 저장소만 받아도 Visual Studio 2019로 빌드되도록 DLL 두 개를 넣었습니다.

| 파일 | 원본 | 버전과 커밋 | SHA-256 |
|---|---|---|---|
| `NexaFramework/NexaFramework.Design.Core.dll` | NexaFramework `src/NexaFramework.Design.Core` (netstandard2.0) | 0.1.0-preview.1, 커밋 `2e4fc70aa06b6273e53f46b0addcc6a0a3f4c403`(PR #1122) | `3f515115f5e88293a6b47b28e18e07a9b7eeaa21ae745eda8d8424879196a737` |
| `NexaFramework/NexaFramework.Design.Wpf.dll` | NexaFramework `src/NexaFramework.Design.Wpf` (net48) | 위와 같음 | `36d5453491ef27e813b72229206d44d597ceaefa80c15fc0a1321b8ad3340687` |

- 앱은 이 라이브러리의 테마, 기본 컨트롤, 확인 창을 씁니다. 더 필요한 패키지는 없습니다.
- DLL을 바꾸면 이 표도 고칩니다. `ProjectFileTests.Library_dlls_match_the_hashes_in_their_readme`가 표의 해시와 파일을 비교합니다.
- 다시 만들 때는 .NET SDK 10.0.4xx로 NexaFramework 작업 폴더에서 아래 명령을 실행하고, `<폴더>`에서 두 DLL만 꺼냅니다. 디버그 정보를 빼야 빌드한 PC의 폴더 경로가 DLL에 남지 않습니다.

  ```
  dotnet build src/NexaFramework.Design.Wpf/NexaFramework.Design.Wpf.csproj -c Release -f net48 -p:DebugType=None -p:DebugSymbols=false -o <폴더>
  ```

## 공개 범위

NexaCoder는 공개 저장소이므로 두 DLL도 함께 공개됩니다. 디컴파일하면 코드가 보입니다. 저장소 주인이 이를 알고 넣기로 했습니다. 소스, PDB, XML 문서는 넣지 않았습니다.
