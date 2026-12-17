# NexaCoder

로컬 LLM 서버(OpenAI 호환 `/v1/chat/completions`)에 붙어서 동작하는 가벼운 C# 코딩 에이전트입니다. [OpenCode](https://github.com/sst/opencode)의 구조를 참고했고, 폐쇄망에서도 빌드하고 실행할 수 있게 만들었습니다.

## 특징
- **로컬 LLM 전용**: llama.cpp `llama-server`, Ollama, vLLM, LM Studio를 지원합니다.
  - native tool calling을 쓰고, 모델이 도구 호출을 텍스트로 쓰는 경우(`<tool_call>`, Qwen3-Coder XML, JSON)도 파싱합니다.
  - `<think>` 블록과 `reasoning_content`는 본문과 분리해서 처리합니다.
- **C# 특화 (Roslyn)**:
  - `find_symbol`, `outline`, `read`의 `symbol` 옵션, `replace_symbol`
  - `find_references`: 컴파일러의 의미 분석으로 참조를 찾습니다. 오버로드와 이름만 같은 다른 멤버를 구분하고, 재정의와 인터페이스 구현도 함께 보여줍니다.
  - 수정할 때마다 문법을 검사하고, 새로 생긴 오류만 보고합니다.
  - C# 14 구문을 파싱합니다.
- **안전한 편집**:
  - 수정 전에 파일을 먼저 읽게 하고, 그 사이 파일이 바뀌면 감지합니다.
  - 공백이나 들여쓰기가 조금 달라도 매칭하고, 실패하면 가장 비슷한 위치를 알려줍니다.
  - CRLF, BOM, CP949 인코딩을 그대로 유지합니다.
  - diff를 보여주고 승인을 받은 뒤 적용합니다.
  - `/undo`는 마지막 요청 하나를 통째로 되돌립니다(바꾼 파일과 대화 모두). `/redo`로 다시 적용할 수 있습니다.
- **빌드·테스트와 자동 수정**:
  - `build`, `test` 도구가 dotnet 또는 Visual Studio의 MSBuild로 빌드하고, 오류를 `파일(줄,열)`과 해당 소스 줄로 요약합니다.
  - 에이전트가 코드를 고치고 빌드하지 않은 채 끝내면 자동으로 빌드하고, 실패하면 오류를 돌려줘 같은 턴에서 고치게 합니다.
  - `run_command`로 git 같은 명령을 실행합니다. 명령마다 승인을 받습니다.
- **세션 저장과 이어하기**:
  - 대화는 단계마다 저장되고, `nexacoder -c`로 이어서 작업할 수 있습니다. `/undo` 목록도 함께 복원됩니다.
  - 컨텍스트가 차면 오래된 도구 출력을 먼저 지우고, 그래도 부족하면 모델이 이전 대화를 요약합니다. 원래 요청은 그대로 남깁니다.
- **MCP 서버 연결**: stdio와 Streamable HTTP 방식의 MCP 서버 도구(이슈 트래커, 사내 문서 검색 등)를 에이전트가 쓸 수 있습니다. 호출마다 승인을 받습니다.
- **권한 규칙**: 경로마다 allow/ask/deny를 지정합니다. `.env`와 키 파일 읽기는 확인을 받고, `.git` 수정은 차단합니다.
- **작은 모델 대응**:
  - 같은 호출을 반복하면 막습니다.
  - 인자 JSON이 조금 깨져 있어도 받아들이고, 도구 이름 별칭을 지원합니다.
  - 컨텍스트가 넘치면 오래된 내용을 정리하고 재시도합니다.
- **의존성**: `Microsoft.CodeAnalysis.CSharp`, `System.Text.Json` 두 개뿐입니다(테스트 제외).

## 빌드와 실행
**.NET Framework 4.8 + C# 9**로 만들었습니다. Visual Studio 2019에서 그대로 열고, 빌드하고, 수정할 수 있습니다.

**실행 환경**:
- Windows 10(1903 이상), Windows 11, Windows Server 2022에는 .NET Framework 4.8이 기본으로 들어 있습니다. `dist` 폴더를 복사해서 `nexacoder.exe`를 바로 실행하면 됩니다. 런타임을 따로 설치할 필요가 없습니다.
- 그보다 오래된 Windows에서는 .NET Framework 4.8 재배포 패키지를 설치하세요.
- Windows 전용입니다.

**Visual Studio**:
- VS 2019 16.8 이상(16.11 권장)과 VS 2022 이상에서 `NexaCoder.sln`을 열면 빌드, 디버깅, 테스트 탐색기가 모두 동작합니다.
- 설치 관리자에서 ".NET 데스크톱 개발" 워크로드를 선택하세요. .NET Framework 4.8 대상 팩, NuGet, 테스트 도구가 이 워크로드에 들어 있습니다.
- .NET SDK는 필요 없습니다. 프로젝트 파일이 SDK 형식(`<Project Sdk="Microsoft.NET.Sdk">`)이 아닌 기존(클래식) 형식이라서, PC에 .NET SDK가 없거나 .NET 6 이상 SDK만 있어도 VS 2019가 프로젝트를 엽니다.
  - SDK 형식으로 바꾸지 마세요. VS 2019는 .NET 6 이상 SDK를 쓰지 못해서 "The SDK 'Microsoft.NET.Sdk' specified could not be found" 오류를 내고 프로젝트를 언로드합니다.

**명령줄 빌드**: `build.ps1`은 vswhere로 Visual Studio(또는 Build Tools for Visual Studio)의 MSBuild를 찾아 빌드합니다. 이어서 vstest로 테스트하고 `.\dist`에 복사합니다.
```powershell
.\build.ps1              # restore, build, test 후 .\dist 에 복사
.\build.ps1 -Vs2019Check # VS 2019 컴파일러(Roslyn 3.11)로 컴파일해서 C# 10 이상 문법이 섞였는지 검사
.\build.ps1 -NoAudit     # 사내 NuGet 미러에서 NU1900 경고가 날 때
.\build.ps1 -MSBuild "C:\...\MSBuild\Current\Bin\MSBuild.exe"   # 특정 MSBuild를 쓸 때
```
- `dotnet build`로는 빌드되지 않습니다. 기존 형식 프로젝트의 NuGet 패키지 참조는 Visual Studio의 MSBuild만 처리합니다.

**코드를 고칠 때**:
- C# 9까지만 씁니다. 다음 문법은 VS 2019에서 컴파일되지 않습니다.
  - file-scoped namespace, raw string(`"""`), collection expression(`[1, 2]`)
  - primary constructor, `required`, `record struct`, global using
- .NET Framework에는 `System.Index`와 `System.Range`가 없어서 `^1`과 `a..b`도 쓸 수 없습니다.
- 빠진 API(`Math.Clamp`, `Path.GetRelativePath`, `string.Contains(char)` 등)는 `src/NexaCoder.Core/Compat.cs`에 있습니다.
- `.editorconfig`가 C# 파일을 UTF-8(BOM)과 LF로 맞추고, 위 문법을 제안하지 않게 합니다.
- 새 `.cs` 파일은 Visual Studio에서 추가하세요. 그러면 `.csproj`에 자동으로 등록됩니다.
  - VS 밖에서 만든 파일은 `.csproj`에 `<Compile Include="파일.cs" />`를 직접 넣어야 컴파일됩니다.
  - 빠뜨리면 `ProjectFileTests`가 실패해서 알려줍니다.

**폐쇄망 NuGet**: 사내 미러에 아래 패키지가 있어야 합니다.
- 실행
  - `System.Text.Json` 10.0.16
  - `Microsoft.CodeAnalysis.CSharp` 5.0.0과 의존성(`Microsoft.CodeAnalysis.Common`, `System.Collections.Immutable`, `System.Reflection.Metadata`, `System.Memory` 등)
- 테스트: `Microsoft.NET.Test.Sdk` 16.11.0, `xunit` 2.4.2, `xunit.runner.visualstudio` 2.4.5
- 선택
  - `Microsoft.Net.Compilers.Toolset` 3.11.0: `-Vs2019Check`용
  - `Microsoft.NETFramework.ReferenceAssemblies`: 4.8 대상 팩이 설치되지 않은 PC용

NexaCoder가 **편집하는 대상 저장소**는 C# 버전과 관계없습니다. Roslyn 5.0이 C# 14까지 파싱합니다.

## LLM 서버 예시
| 서버 | 실행 | baseUrl |
|---|---|---|
| llama.cpp | `llama-server -m model.gguf --jinja -c 32768` | `http://127.0.0.1:8080/v1` |
| Ollama | `OLLAMA_CONTEXT_LENGTH=32768 ollama serve` | `http://127.0.0.1:11434/v1` |
| vLLM | `vllm serve <model> --enable-auto-tool-choice --tool-call-parser hermes` | `http://127.0.0.1:8000/v1` |

tool calling을 학습한 코딩 모델(Qwen3-Coder, Qwen2.5-Coder, gpt-oss 등)을 권장합니다. `contextWindow`는 서버에 설정한 값과 반드시 같아야 합니다.

## 사용법
```powershell
nexacoder init        # 저장소에 nexacoder.json 생성 (전체 옵션은 nexacoder.example.json 참고)
nexacoder ping        # 서버 연결과 속도 확인
nexacoder toolcheck   # 모델의 tool calling 지원 확인, native/text 모드 추천
nexacoder             # 대화 모드 (/help로 명령 목록)
nexacoder -c          # 가장 최근 세션 이어하기 (run -c 도 가능)
nexacoder sessions    # 저장된 세션 목록
nexacoder run "OrderService.Submit에 null 체크 추가해줘"
nexacoder check       # LLM 없이 빌드 설정 확인: 어떤 도구로 무엇을 빌드하는지 보여주고 한 번 빌드
nexacoder check --test --filter OrderTests   # 테스트까지 실행
nexacoder projects    # LLM 없이 참조 찾기 설정 확인: 프로젝트마다 메모리에서 컴파일하고 오류 수를 보여줌
nexacoder refs OrderService.Submit           # find_references를 직접 실행 (파일:줄 도 가능: src/Order.cs:42)
nexacoder mcp         # LLM 없이 MCP 서버를 시작하고 도구 목록 확인
nexacoder eval        # evals/tasks 로 모델과 설정 비교
```

Windows PowerShell 5.1은 파이프 출력 인코딩(`$OutputEncoding`)이 기본값 ASCII라서, 파이프로 프롬프트를 넘기면(`"..." | nexacoder run`) 한글이 `?`로 바뀝니다. 프롬프트는 인자로 넘기거나, 먼저 `$OutputEncoding = [Text.UTF8Encoding]::new($false)`를 실행하세요.

대화 모드 명령:

| 명령 | 설명 |
|---|---|
| `/plan`, `/build` | 읽기 전용 모드로 전환, 다시 편집 허용 |
| `/undo` | 마지막 요청을 되돌림: 바꾼 파일을 복원하고 대화에서도 뺌 (반복 가능) |
| `/redo` | `/undo`로 되돌린 요청을 다시 적용 |
| `/changes` | 이 세션에서 바뀐 파일 목록 |
| `/diff [파일]` | 바뀐 내용을 diff로 보기 (세션 시작 전과 비교) |
| `/compact` | 지금까지의 대화를 요약해서 컨텍스트를 비움 |
| `/new` (`/clear`) | 새 세션 시작. 이전 세션은 저장된 채로 남음 |
| `/sessions`, `/resume <id>` | 저장된 세션 목록, 다른 세션으로 전환 |
| `/status` | 세션, 모드, 컨텍스트 사용량, 저장 파일 위치 |
| `/mcp` | MCP 서버 상태와 도구 목록 |
| `/exit` | 종료 |

## 되돌리기
`/undo`는 요청 단위로 되돌립니다. 한 요청에서 파일 여러 개를 고쳤다면 모두 요청 전 상태로 돌아가고, 새로 만든 파일은 지워집니다.
- 어떤 파일을 어떻게 되돌릴지 먼저 보여줍니다.
- 요청과 답변도 대화에서 빠지므로, 모델은 되돌린 작업을 기억하지 않습니다. 요약된 요청이면 대화는 그대로 두고 "파일을 되돌렸다"는 메모를 모델에게 전달합니다.
- NexaCoder가 쓴 뒤에 사용자가 파일을 고쳤다면 "그 변경이 사라진다"고 경고하고 확인을 받습니다.
- `run_command`로 실행한 명령의 결과(패키지 설치 등)는 되돌리지 못하며, 그런 명령이 있었다면 목록으로 알려줍니다.
- `/redo`는 되돌리기 직전 상태를 그대로 다시 씌웁니다. 새 요청을 보내면 `/redo`는 더 이상 쓸 수 없습니다.
- 세션을 이어가도(`-c`) `/undo`는 그대로 쓸 수 있습니다. `/redo`는 프로그램을 끄면 사라집니다.
- 바뀐 파일의 원본은 `.nexacoder/backups`에 있습니다.

## 세션과 컨텍스트
**저장**: 세션은 단계마다 `.nexacoder/sessions/<id>.json`에 저장됩니다. 프로그램이 도중에 꺼져도 마지막 단계까지 남습니다.
- 같은 폴더의 `<id>.jsonl`에는 모델에 보낸 모든 메시지가 기록됩니다(디버깅용).
- `.nexacoder` 폴더는 자체 `.gitignore`가 있어서 git에 올라가지 않습니다. 오래된 세션은 이 폴더에서 직접 지우면 됩니다.

**이어하기**:
- `nexacoder -c`는 가장 최근에 쓴 세션을, `nexacoder -s <id>`는 지정한 세션을 이어갑니다. id는 일부만 써도 됩니다(예: 끝 4글자).
- `run`에도 쓸 수 있습니다: `nexacoder run -c "이어서 테스트도 고쳐줘"`.
- `/undo` 목록도 복원됩니다.
- 모델에게는 "그 사이 파일이 바뀌었을 수 있으니 다시 읽고 고치라"는 메모가 함께 전달됩니다.

**컨텍스트가 찰 때** (`llm.contextWindow` 기준):
1. 오래된 도구 출력(파일 내용, 검색 결과)을 지웁니다. 모델은 필요하면 도구를 다시 실행합니다.
2. 그래도 부족하면 모델에게 이전 대화를 요약하게 하고, 그 부분을 요약으로 바꿉니다. 요약에는 요청, 바꾼 파일, 알아낸 사실, 남은 작업이 들어갑니다.
   - 진행 중인 요청은 요약과 별도로 원문 그대로 남깁니다.
   - 최근 단계는 요약하지 않고 그대로 둡니다.
3. 요약에 실패하거나 `agent.compaction`이 `"drop"`이면 오래된 턴을 지웁니다.

`/compact`로 언제든 직접 요약할 수 있습니다. 긴 작업을 끝내고 다음 작업으로 넘어가기 전에 쓰면 좋습니다.

## 빌드·테스트와 자동 수정
새 PC나 새 저장소에서는 먼저 `nexacoder check`(테스트까지 보려면 `--test`)로 빌드가 되는지 확인하세요. 에이전트가 보는 결과를 그대로 출력합니다.

**무엇을 빌드하나**: 저장소 루트의 `.sln`이 하나면 그것을, 없으면 하나뿐인 프로젝트를 빌드합니다. 여러 개면 `build.target`을 지정하세요. 에이전트는 `project` 인자로 프로젝트 하나만 빌드할 수도 있습니다.

**어떤 도구로 빌드하나** (`build.tool`, 기본 `auto`):
- 모든 프로젝트가 SDK 형식(`<Project Sdk="...">`)이고 .NET SDK가 설치돼 있으면 `dotnet build` / `dotnet test`를 씁니다.
- 예전 형식 프로젝트(.NET Framework, `packages.config`)가 있으면 Visual Studio 2017/2019/2022 또는 Build Tools의 `MSBuild.exe`로 빌드합니다. vswhere로 찾고, 못 찾으면 `build.msbuildPath`를 지정하세요. `packages.config` 패키지도 복원합니다(MSBuild 16.5 이상, 즉 VS 2019 16.5 이상).
- MSBuild로 빌드할 때 테스트는 Visual Studio의 `vstest.console.exe`로 실행합니다(MSTest, NUnit, xUnit). 테스트 어셈블리는 프로젝트의 `OutputPath`에서 찾습니다.
- 다른 방식이 필요하면 `build.buildCommand`, `build.testCommand`에 명령을 직접 적으세요. cmd.exe로 실행하고, `{configuration}`, `{filter}`, `{results}`(TRX 결과 폴더)를 바꿔 넣습니다.
- 컴파일러 메시지는 영어로 받습니다(`VSLANG=1033`, `DOTNET_CLI_UI_LANGUAGE=en`). 모델이 영어 메시지를 가장 잘 이해하기 때문입니다.

**자동 확인** (`build.verify`, 기본 `build`):
- 에이전트가 소스·프로젝트 파일을 고치고 빌드하지 않은 채 답을 끝내면 NexaCoder가 빌드합니다.
- 실패하면 오류 목록을 에이전트에게 돌려주고, 에이전트는 같은 턴에서 고칩니다. 최대 `build.maxFixAttempts`(기본 3)번 반복합니다.
- 원래 있던 오류라면 에이전트가 그렇게 답하고 끝낼 수 있습니다.
- NuGet 복원 실패처럼 빌드 환경 문제는 에이전트가 아니라 사용자에게 알립니다. 솔루션이나 빌드 도구가 없으면 한 번 알리고 그 세션에서는 끕니다.
- `"test"`로 두면 테스트까지 실행하고, `"off"`로 두면 끕니다.

**권한**:
- `build`와 `test`는 기본으로 허용됩니다.
- `run_command`는 매번 승인을 받습니다. "always"는 그 명령줄에만 적용됩니다.
- 규칙으로 허용할 수 있습니다: `{ "action": "command", "path": "git status*", "effect": "allow" }`. `*`는 아무 글자와 맞습니다.
- `&`, `|`, `>`, `<`, `^`, `%` 등이 들어간 명령(연결, 파이프, 리디렉션, 변수)은 허용 규칙이 있어도 승인을 받습니다.
- `-y`(`autoApprove`)는 명령도 승인 없이 실행합니다.

## 참조 찾기 (find_references)
에이전트는 멤버 이름을 바꾸거나 시그니처를 고치기 전에 `find_references`로 쓰는 곳을 모두 찾습니다. grep과 달리 컴파일러가 이름을 해석하므로 다음을 구분합니다.
- 오버로드: 선언한 줄로 찾으면 그 오버로드의 호출만, 형식 이름과 함께 찾으면 그 형식의 오버로드 전체
- 이름만 같은 다른 형식의 멤버, 주석과 문자열 안의 같은 단어
- 재정의(`override`)와 인터페이스 구현(명시적 구현 포함). 이들을 거친 호출에는 `through an override`, `through an implementation` 표시가 붙습니다.
- 쓰는 방식: `call`, `new`, `write`, `read/write`, `base type`, `attribute`, `type`, `nameof`, `using`
- 지역 변수와 매개 변수(파일과 줄로 지정), 생성자, 인덱서, 참조한 DLL의 형식과 멤버(`Console.WriteLine`)

**동작 방식**: MSBuild를 실행하지 않고 NexaCoder가 `.csproj`를 직접 읽어 메모리에서 컴파일합니다.
- SDK 형식과 예전 형식 프로젝트를 모두 읽습니다. `Directory.Build.props`, 조건(`Condition`), `Compile Include/Remove`, `ProjectReference`, `DefineConstants`, `LangVersion`, `ImplicitUsings`를 반영합니다.
- 패키지 참조는 복원 결과(`obj/project.assets.json`)에서, 예전 형식의 DLL 참조는 `HintPath`에서 찾습니다.
- .NET Framework 참조 어셈블리는 `Reference Assemblies` 폴더, `Microsoft.NETFramework.ReferenceAssemblies` 패키지, Windows의 .NET Framework 폴더 순으로 찾습니다. .NET Core와 .NET 5 이상은 dotnet 설치 폴더의 `packs`에서 찾습니다.
- 파일이 바뀌면 바뀐 파일만 다시 파싱합니다. 첫 실행은 프로젝트 크기에 따라 몇 초 걸립니다.

MSBuildWorkspace(Roslyn의 MSBuild 연동)는 쓰지 않았습니다. 별도 빌드 호스트 프로세스와 최신 MSBuild가 필요해 VS 2019의 MSBuild 16에서는 동작을 보장할 수 없고, 폐쇄망에 들여와야 할 DLL도 크게 늘기 때문입니다.

**정확도를 높이려면**:
- 저장소를 한 번 빌드(또는 복원)해 두세요. `obj/project.assets.json`이 없으면 패키지 참조를 찾지 못합니다.
- `nexacoder projects`로 프로젝트마다 컴파일 오류가 없는지 확인하세요. 오류가 난 곳의 이름은 해석되지 않아 참조를 놓칠 수 있습니다. 해석되지 않은 사용은 결과에 개수가 따로 나오니, 그때는 grep으로 확인하세요.
- 소스 생성기는 실행하지 않습니다. WPF의 `obj/Debug/**/*.g.cs`처럼 빌드가 남긴 생성 파일은 포함합니다.
- 사용자 지정 MSBuild 타깃이 소스나 참조를 추가하는 프로젝트는 그 부분이 빠집니다.
- 결과 수는 `limits.findReferencesMaxResults`(기본 100)로 제한합니다.

## MCP 서버 (외부 도구)
[MCP](https://modelcontextprotocol.io) 서버의 도구를 에이전트에 붙입니다. 이슈 트래커, 사내 문서 검색, DB 조회처럼 NexaCoder에 없는 도구를 쓸 수 있습니다. MCP SDK 없이 직접 구현해서 추가 DLL이 없습니다.

```jsonc
{
  "mcpServers": {
    // stdio: 서버 프로세스를 실행하고 표준 입출력으로 통신합니다.
    "tickets": {
      "command": "node",
      "args": ["C:/tools/tickets-mcp/index.js"],
      "env": { "TICKETS_TOKEN": "${TICKETS_TOKEN}" }
    },
    // Streamable HTTP
    "docs": {
      "url": "http://docs.internal:8080/mcp",
      "headers": { "Authorization": "Bearer ${DOCS_TOKEN}" },
      "tools": ["search", "get_page"]   // 이 도구만 씀 (비우면 전부)
    }
  }
}
```

- 모델에는 `서버_도구` 이름(예: `tickets_get_ticket`)으로 보입니다. 기본 도구와 이름이 겹치면 기본 도구가 우선합니다.
- 설정 값의 `${이름}`은 환경 변수 값으로 바뀝니다. 토큰은 설정 파일에 적지 말고 환경 변수에 두세요.
- `command`가 경로 없는 이름이면 PATH에서 PATHEXT 확장자로 찾고, 저장소 폴더는 찾지 않습니다. `.cmd`/`.bat`(예: `npx.cmd`)는 `cmd.exe`로 실행합니다. 작업 폴더는 `cwd`(저장소 기준 상대 경로 가능)이고, 없으면 저장소 루트입니다.
- 서버는 세션을 시작할 때 연결합니다. 연결에 실패해도 세션은 계속되고, `/mcp`나 `nexacoder mcp`로 이유를 볼 수 있습니다. 서버 프로세스가 죽으면 다음 호출 때 다시 시작합니다.
- 시간 제한: `timeoutSeconds`(기본 120)는 도구 호출 하나, `startupTimeoutSeconds`(기본 30)는 연결과 도구 목록 받기입니다. `"enabled": false`로 끌 수 있습니다.

**승인**:
- MCP 도구 호출은 인자를 보여주고 승인을 받습니다. `[a]lways`는 그 도구 하나에만 적용됩니다. 규칙으로 허용할 수도 있습니다: `{ "action": "mcp", "path": "docs/*", "effect": "allow" }`. 경로는 `서버/도구`이고, 모든 서버는 `**`입니다.
- 저장소의 `nexacoder.json`에 정의된 서버는 시작하기 전에 확인을 받습니다. 저장소를 받아서 열기만 해도 그 안에 적힌 프로그램이 실행되는 것을 막기 위해서입니다. `[a]lways`로 답하면 `~/.nexacoder/trusted-mcp.json`에 기억하고, 정의(명령, 인자, 환경 변수, URL)가 바뀌면 다시 묻습니다. `~/.nexacoder/config.json`이나 `--config`로 정의한 서버는 묻지 않습니다.
- 계획 모드(`/plan`, `--plan`)에서는 서버가 읽기 전용(`readOnlyHint`)으로 표시한 도구만 씁니다.
- `-y`(`autoApprove`)는 MCP 호출과 저장소 서버 시작도 묻지 않습니다. 거부(deny) 규칙은 그대로 적용됩니다.

**제한**:
- 도구만 지원합니다. 리소스, 프롬프트, 샘플링, elicitation은 지원하지 않습니다.
- 예전 HTTP+SSE 전송(GET `/sse`로 연결하는 2024-11-05 방식)과 OAuth 로그인은 지원하지 않습니다. 토큰은 `headers`로 넘기세요.
- MCP 도구가 바꾼 파일이나 외부 상태는 `/undo`로 되돌리지 못합니다.

## 구조
- `src/NexaCoder.Core`: LLM 클라이언트, 에이전트 루프, 권한, 파일 처리, 설정
  - `Build/`: 프로세스 실행, dotnet/MSBuild/vstest 찾기, 빌드 출력과 TRX 결과 해석
  - `Mcp/`: MCP 클라이언트(JSON-RPC, stdio·HTTP 전송), MCP 도구와 서버 관리
- `src/NexaCoder.Tools`: read/glob/grep/outline/find_symbol/find_references/edit/replace_symbol/write/build/test/run_command, Roslyn
  - `CSharp/`: 구문 분석, `.csproj` 읽기와 참조 어셈블리 찾기, 메모리 컴파일과 참조 찾기
- `src/NexaCoder.Cli`: 콘솔 UI와 명령 (실행 파일 `nexacoder`)
- `tests/NexaCoder.Tests`: xUnit 테스트
- `evals/tasks`: 모델 평가용 작업
- `Directory.Build.props`, `Directory.Build.targets`: 모든 프로젝트의 공통 설정(C# 9, 바인딩 리디렉션, Roslyn 언어 리소스 제외)

## 다음 단계
1. 다른 언어(TypeScript 등)의 구문 인식
2. MCP 리소스와 프롬프트

## 라이선스
MIT. [LICENSE](LICENSE)를 보세요.