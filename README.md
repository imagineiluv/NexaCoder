<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/readme/hero-dark.svg">
  <img src="docs/images/readme/hero-light.svg" alt="NexaCoder. 로컬 LLM으로 C# 코드를 찾고, 고치고, 빌드와 시험까지 돌려 보는 도구" width="100%">
</picture>

# NexaCoder

사내나 내 PC에 띄운 LLM 서버로 C# 코드를 고치는 Windows용 코딩 에이전트입니다. 코드를 찾아 읽고, 고치고, 빌드해 보고, 실패하면 오류를 보고 다시 고칩니다. 서버는 OpenAI 호환 `/v1/chat/completions`를 지원하면 됩니다.

콘솔(`nexacoder`)과 창(`nexacoder-desktop`)으로 쓸 수 있고, 둘은 설정과 세션을 함께 씁니다. 인터넷이 없는 PC에서도 빌드하고 실행할 수 있게 만들었습니다. [OpenCode](https://github.com/sst/opencode)의 구조를 참고했습니다.

> [!IMPORTANT]
> LLM 모델과 서버는 들어 있지 않으므로 따로 준비해야 합니다. 처음 실행할 때 만들어지는 `nexacoder.json`은 `"autoApprove": false`로 시작합니다. 수정·빌드·테스트와 명령은 승인 정책에 따르며, 신뢰하는 저장소에서만 자동 승인을 선택하세요.

[사용 예](#사용-예) · [시작하기](#시작하기) · [구조](#구조) · [지금 되는 것](#지금-되는-것) · [사용 설명서](#사용-설명서)

## 사용 예

작업할 저장소에서 하고 싶은 일을 적습니다.

```powershell
cd C:\src\MyApp
nexacoder run "OrderService.Submit에 null 체크 추가해줘"   # 한 번 실행하고 끝
nexacoder                                                  # 콘솔에서 대화
nexacoder-desktop C:\src\MyApp                             # 창에서 대화
```

파일을 직접 가리킬 수도 있습니다. 결과가 마음에 들지 않으면 대화 중에 `/undo`로 마지막 요청을 되돌립니다.

```text
@src/OrderService.cs:40-80 이 부분 설명해줘
```

모델이 C# 작업을 얼마나 하는지는 `nexacoder eval`로 재 봅니다. 준비된 작업을 맡긴 뒤 빌드와 시험으로 채점합니다. 결과는 이런 모양으로 나옵니다.

```text
Summary
  Task                   Category  Pass   Steps   Time  Tokens
  bugfix-negative-stock  bugfix    1/1        4     4s   12.3k
  bugfix-total           bugfix    0/1        3     2s    9.4k

  bugfix 50

Score: 50.0 / 100  (1/2 tasks passed every run)
```

## 시작하기

Windows 10(1903 이상)이나 11, Visual Studio 2019 16.8 이상 또는 2022의 `.NET 데스크톱 개발` 워크로드가 필요합니다. 빌드한 `dist` 폴더를 복사해 쓰는 PC에는 따로 설치할 것이 없습니다.

```powershell
git clone https://github.com/imagineiluv/NexaCoder.git
cd NexaCoder
.\build.ps1
.\dist\nexacoder.exe ping
```

`ping`을 처음 실행하면 `nexacoder.exe` 옆에 `nexacoder.json`이 생깁니다. 서버 주소와 모델 이름을 고친 뒤 다시 실행해 연결을 확인합니다.

```jsonc
{
  "llm": {
    "baseUrl": "http://127.0.0.1:8080/v1",   // LLM 서버 주소. /v1까지
    "model": "qwen3-coder",                  // 서버의 모델 이름
    "contextWindow": 32768                   // 서버에 설정한 값과 같게
  },
  "autoApprove": false                       // 수정과 명령을 하나씩 확인
}
```

`nexacoder toolcheck`는 그 모델이 도구를 제대로 부르는지 확인합니다. 폴더 복사와 PATH 등록까지는 [빠른 시작](#빠른-시작)에, 서버별 실행 방법은 [LLM 서버](#llm-서버)에 있습니다.

## 구조

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/readme/structure-dark.svg">
  <img src="docs/images/readme/structure-light.svg" alt="구성도. 콘솔과 데스크톱 앱이 NexaCoder.Tools의 편집과 분석 도구를 쓰고, NexaCoder.Core가 LLM 서버, MCP 서버, 빌드 프로그램과 통신한다" width="100%">
</picture>

| 폴더 | 맡는 일 |
|---|---|
| [`src/NexaCoder.Core`](src/NexaCoder.Core) | 에이전트 루프, LLM과 MCP 통신, 권한, 세션, 빌드 출력 읽기 |
| [`src/NexaCoder.Tools`](src/NexaCoder.Tools) | 파일 읽기와 편집, Roslyn으로 하는 C# 분석, 설정 읽기 |
| [`src/NexaCoder.Screen`](src/NexaCoder.Screen) | 다른 프로그램의 창을 글로 읽고 조작하는 도우미 프로그램 |
| [`src/NexaCoder.Cli`](src/NexaCoder.Cli) | 콘솔 프로그램과 모델 평가 |
| [`src/NexaCoder.Desktop`](src/NexaCoder.Desktop) | WPF 창 |
| [`tests/NexaCoder.Tests`](tests/NexaCoder.Tests) | LLM 서버 없이 도는 xUnit 시험 |
| [`evals`](evals) | 모델 평가에 쓰는 작업과 예제 솔루션 |

## 지금 되는 것

| 기능 | 되는 것 | 아직 안 되는 것 |
|---|---|---|
| LLM 서버 | llama.cpp, Ollama, vLLM, SGLang, LM Studio | 모델 내려받기와 서버 띄우기 |
| C# 코드 | 정의와 참조 찾기, 이름 바꾸기, 메서드 단위 수정, 문법 검사 | 다른 언어의 구문 인식 |
| 편집 | 인코딩과 줄 끝 유지, diff 확인, 요청 단위 되돌리기 | `rename_symbol`로 문자열, 주석, XAML 안의 이름 바꾸기. 위치만 알려 줍니다 |
| 빌드와 시험 | MSBuild나 dotnet으로 빌드하고, 실패하면 오류를 모델에 돌려주기 | Windows가 아닌 PC에서 실행하기 |
| 권한 | 읽기, 수정, 명령, 웹, 저장소 밖 폴더마다 허용, 확인, 차단 | 저장소에 든 설정으로 권한 넓히기. 일부러 막아 두었습니다 |
| 연결 | MCP 서버의 도구, 웹 조회(기본은 꺼짐), 마크다운 위키 | MCP의 리소스와 프롬프트 |

## 사용 설명서

여기부터는 자세한 설명입니다.

| 찾는 것 | 제목 |
|---|---|
| 기능 전체 목록 | [특징](#특징) |
| 설치, 연결, 실행 옵션 | [빠른 시작](#빠른-시작), [실행하기](#실행하기), [설정 파일](#설정-파일), [LLM 서버](#llm-서버) |
| 대화 명령과 창 사용법 | [사용법](#사용법), [데스크톱 앱](#데스크톱-앱), [되돌리기](#되돌리기), [세션과 컨텍스트](#세션과-컨텍스트) |
| 저장소별 메모와 빌드 확인 | [프로젝트 메모](#프로젝트-메모-agentsmd), [자동 빌드와 테스트](#자동-빌드와-테스트), [권한](#권한) |
| 회사에서 쓸 서버와 폴더 정하기 | [회사 정책 파일](#회사-정책-파일-선택) |
| 외부 도구와 자료 | [웹 조회](#웹-조회-선택), [프로젝트 위키](#프로젝트-위키-선택), [MCP 서버](#mcp-서버-외부-도구) |
| 긴 작업 맡기기 | [목표 모드](#목표-모드-goal), [서브에이전트](#서브에이전트-선택) |
| 모델 비교 | [모델 평가](#모델-평가-eval) |
| 문제가 생겼을 때 | [테스트하기](#테스트하기), [문제 해결](#문제-해결) |
| 코드 고치기 | [개발하기](#개발하기) |

## 특징
- **로컬 LLM 전용**: llama.cpp `llama-server`, Ollama, vLLM, SGLang, LM Studio를 지원합니다.
  - native tool calling을 쓰고, 모델이 도구 호출을 텍스트로 쓰는 경우(`<tool_call>`, Qwen3-Coder XML, JSON)도 파싱합니다.
  - `<think>` 블록과 `reasoning_content`는 본문과 분리해서 처리합니다.
- **C# 특화 (Roslyn)**:
  - `find_symbol`, `outline`, `read`의 `symbol` 옵션, `replace_symbol`
  - `rename_symbol`: 컴파일러가 찾은 모든 사용처(재정의, 인터페이스 구현, 생성자, `nameof`, `cref`)의 이름을 한 번에 바꿉니다. 바꾼 뒤 컴파일되지 않거나 다른 이름과 겹치면 아무것도 바꾸지 않습니다. 문자열, 주석, XAML은 바꾸지 않고 위치만 알려 줍니다
  - `find_references`: 컴파일러의 의미 분석으로 참조를 찾습니다. 오버로드와 이름만 같은 다른 멤버를 구분하고, 재정의와 인터페이스 구현도 함께 보여줍니다.
  - 코드를 설명하거나 분석해 달라는 요청에는 NexaCoder가 호출 흐름(인터페이스 뒤의 클래스, 이벤트, 리플렉션 포함)을 먼저 따라가서 그 코드와 함께 모델에게 줍니다([코드 분석](#코드-분석-호출-흐름)).
  - `changes`: 이번 요청(또는 세션 전체)에서 바꾼 파일과 diff를 모델이 스스로 확인합니다. git이 없어도 됩니다.
  - 수정할 때마다 문법을 검사하고, 새로 생긴 오류만 보고합니다.
  - WPF의 XAML은 빌드가 알려 주지 않는 것도 봅니다. 공개 속성이 없는 이름으로 가는 바인딩은 화면에 아무것도 나오지 않고, 찾을 수 없는 `StaticResource`는 창을 열 때 프로그램이 죽습니다. 수정 직후 비슷한 이름과 함께 짚어 줍니다. C#에서 지운 속성을 XAML이 아직 쓰면 끝내기 전에 알려 줍니다. `DataTable`처럼 이름이 실행 중에 정해지는 데이터나 외부 라이브러리의 리소스가 있으면 말하지 않습니다.
  - 200줄 이하인 파일은 모델이 일부만 달라고 해도 처음에는 통째로 보여 줍니다. 나눠 읽느라 단계를 쓰지 않게 합니다. 두 번째부터는 달라는 줄만 보여 줍니다.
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
  - 워크플로우·YAML처럼 빌드가 읽지 않는 파일은 `build.checks`에 적은 검사 명령으로 같은 방식으로 확인합니다([자동 빌드와 테스트](#자동-빌드와-테스트)).
  - `run_command`로 git 같은 명령을 실행합니다. 명령마다 승인을 받습니다.
- **SQLite 파일**: 표 구조와 행을 읽고(`read`, `sqlite_query`), SQL로 고칩니다(`sqlite_execute`). 바뀔 행을 먼저 보여 주고 승인을 받으며, `/undo`로 되돌립니다([SQLite 파일](#sqlite-파일)).
- **Word 문서**: 설치된 Word로 열어서 본문, 표, 메모, 변경 내용을 읽습니다([Word 문서](#word-문서)).
- **세션 저장과 이어하기**:
  - 대화는 단계마다 저장되고, `nexacoder -c`로 이어서 작업할 수 있습니다. `/undo` 목록도 함께 복원됩니다.
  - 컨텍스트가 차면 오래된 도구 출력을 먼저 지우고, 그래도 부족하면 모델이 이전 대화를 요약합니다. 원래 요청은 그대로 남깁니다.
- **프로젝트 메모**: `/init`이 저장소를 살펴보고 `AGENTS.md`(빌드 방법, 구조, 규칙)를 씁니다. `/remember`로 한 줄씩 더할 수 있고, 모델은 요청마다 이 파일을 읽습니다. `~/.nexacoder/AGENTS.md`는 모든 저장소에 적용됩니다. `AGENTS.md`가 없으면 `/init`을 권합니다. 모델도 `remember` 도구로 다음 세션에 필요한 사실을 `.nexacoder/memory.md`에 직접 적습니다.
- **웹 조회 (선택)**: 켜면 `web_fetch`, `web_search`로 문서를 찾아봅니다. 기본은 꺼져 있고, 페이지마다 승인을 받습니다([웹 조회](#웹-조회-선택)).
- **창 읽기와 조작 (선택)**: 켜면 열려 있는 다른 프로그램의 창을 글로 읽고, 버튼을 누르거나 값을 입력합니다. 그림을 못 보는 모델도 쓸 수 있고, 프로그램마다 승인을 받습니다([창 읽기와 조작](#다른-프로그램의-창-읽기와-조작-선택)).
- **프로젝트 위키 (선택)**: 팀이 코드 설명을 마크다운 위키(Obsidian 등)로 쓰고 있다면, 에이전트가 `index.md`를 먼저 보고 `wiki_search`, `wiki_read`로 페이지를 찾아 읽은 다음 코드를 봅니다([프로젝트 위키](#프로젝트-위키-선택)).
- **MCP 서버 연결**: stdio와 Streamable HTTP 방식의 MCP 서버 도구(이슈 트래커, 사내 문서 검색 등)를 에이전트가 쓸 수 있습니다. 호출마다 승인을 받습니다. NexaEmulator와 NexaSimulator는 이 PC에 있으면 설정 없이 붙습니다.
- **권한 규칙**: 경로마다 allow/ask/deny를 지정합니다. `.env`와 키 파일 읽기는 확인을 받고, `.git` 수정은 차단합니다.
- **데스크톱 앱**: `nexacoder-desktop.exe`는 같은 에이전트를 OpenCode 화면처럼 생긴 창(WPF)에서 씁니다. 수정 diff는 줄 번호와 함께 보여주고, 승인은 Enter 한 번으로 합니다. diff 줄을 누르면 Visual Studio나 VS Code의 그 줄이 열립니다. 자세한 내용은 [데스크톱 앱](#데스크톱-앱)을 보세요.
- **모델 평가**: `nexacoder eval`이 모델에게 예제 작업을 맡기고 빌드와 숨은 테스트로 0~100점을 매깁니다.
- **작은 모델 대응**:
  - 같은 호출을 반복하거나 두 호출을 번갈아 되풀이하면 막습니다. 같은 도구가 세 번 연달아 실패하거나 한 파일 수정이 두 번 실패하면 다시 읽고 다른 방법을 쓰라고 알려줍니다.
  - 모델 이름을 보고 권장 샘플링 값을 보냅니다(Qwen3-Coder: temperature 0.7, top_p 0.8, top_k 20, repetition_penalty 1.05, gpt-oss: 1.0, DeepSeek-V4.1-Flash, GLM-5.3-Flash, Muse Glimmer 등). 설정에 적은 값이 우선합니다. gpt-oss와 Muse Glimmer는 도구 호출 사이의 추론을, DeepSeek V4.1과 GLM-5.3은 모든 답변의 추론을 다시 보내 줍니다.
  - "이제 파일을 읽겠습니다"처럼 할 일을 말만 하고 도구를 부르지 않고 멈추면 이어서 하라고 두 번까지 요청합니다.
  - 단계가 셋 이상인 작업은 `todo_write`로 할 일 목록을 먼저 쓰게 합니다. 끝나지 않은 항목이 있으면 목록을 매번 최신 도구 결과 뒤에 다시 보여주고(요청에만 붙이고 기록에는 남기지 않음), 열린 항목을 두고 끝내려 하면 이어서 하거나 목록을 정리하라고 요청합니다.
  - 시스템 프롬프트에 폴더별 C# 타입 지도(`# Types by folder`)를 넣어 어디를 볼지 먼저 압니다. 생성 코드와 private 타입은 빼고, 크기는 `agent.typeMapChars`(기본 3,000자, 0이면 끔)입니다. 테스트와 예제 폴더는 뒤로 밀립니다.
  - 인자 JSON이 조금 깨져 있어도 받아들이고, 도구 이름 별칭을 지원합니다. 정규식(`\s`, `\b`)이나 Windows 경로(`src\Services`)의 `\`를 JSON 규칙대로 두 번 쓰지 않아도 쓴 그대로 읽습니다.
  - 컨텍스트가 넘치면 오래된 내용을 정리하고 재시도합니다.
  - 답 없이 끝나거나 출력 한도에서 끊기면 답을 다시 요청하거나 이어 쓰게 합니다. 단계 한도나 반복 호출로 멈출 때는 한 일과 남은 일을 정리해 달라고 합니다.
- **의존성**: `Microsoft.CodeAnalysis.CSharp`, `System.Text.Json`, `YamlDotNet`, 창 읽기용 `FlaUI.UIA3`, 그리고 데스크톱 앱의 Google 검색용 `Microsoft.Web.WebView2`뿐입니다(테스트 제외).

## 빠른 시작
처음 쓰는 경우 이 네 단계만 따라 하면 됩니다. 이미 빌드된 `dist` 폴더를 받았다면 1단계는 건너뜁니다.

**1. 빌드** (개발 PC에서 한 번)

Visual Studio 2019(16.8 이상) 또는 2022에 ".NET 데스크톱 개발" 워크로드가 있으면 됩니다. .NET SDK는 필요 없습니다.
```powershell
git clone https://github.com/imagineiluv/NexaCoder
cd NexaCoder
.\build.ps1
```
빌드하고 테스트한 뒤 `dist` 폴더에 실행 파일을 모읍니다. 이 폴더를 통째로 원하는 곳에 복사하고 PATH에 추가하면 어디서든 `nexacoder`를 쓸 수 있습니다. 실행할 PC(Windows 10/11)에는 설치할 것이 없습니다.
```powershell
New-Item -ItemType Directory -Force C:\tools\nexacoder | Out-Null
Copy-Item .\dist\* C:\tools\nexacoder -Recurse -Force
[Environment]::SetEnvironmentVariable('Path', [Environment]::GetEnvironmentVariable('Path', 'User') + ';C:\tools\nexacoder', 'User')
```
PATH는 새로 연 PowerShell 창부터 적용됩니다.

**2. 서버 연결** (처음 한 번)

`nexacoder ping`을 처음 실행하면 `nexacoder.exe` 옆에 `nexacoder.json`이 만들어집니다. 서버 주소와 모델 이름만 고치면 됩니다.
```jsonc
{
  "llm": {
    "baseUrl": "http://gpu01:8000/v1",   // 서버 주소. /v1까지 씁니다
    "model": "qwen3-coder",              // 서버의 모델 이름. nexacoder ping이 목록을 보여줍니다
    "contextWindow": 32768               // 서버에 설정한 컨텍스트 크기와 같게
  },
  "autoApprove": false                   // 승인 정책에 따라 확인. -y도 일반 읽기/수정/빌드/테스트에만 적용
}
```
서버를 띄우는 방법은 [LLM 서버](#llm-서버)를 보세요.

**3. 연결 확인**
```powershell
nexacoder ping        # 서버 응답, 모델 목록, 응답 속도
nexacoder toolcheck   # 모델이 도구 호출을 제대로 하는지 확인하고 native/text 모드를 추천
nexacoder imagecheck  # 모델이 그림을 보는지 확인 (화면 캡처를 붙여 쓰려면)
```

**4. 쓰기**
```powershell
cd C:\src\MyApp
nexacoder                                            # 콘솔에서 대화
nexacoder-desktop C:\src\MyApp                       # 창에서 대화
nexacoder run "OrderService.Submit에 null 체크 추가해줘"   # 한 번 실행하고 끝
```
모델의 코딩 실력을 점수로 보려면 아무 폴더에서 `nexacoder eval`을 실행하세요([모델 평가](#모델-평가-eval)).

## 실행하기
**실행 환경**:
- Windows 10(1903 이상), Windows 11, Windows Server 2022에는 .NET Framework 4.8이 기본으로 들어 있어서 `dist` 폴더만 복사하면 바로 실행됩니다. 그보다 오래된 Windows에서는 .NET Framework 4.8 재배포 패키지를 설치하세요.
- Windows 전용입니다.
- NexaCoder가 **편집하는 저장소**는 C# 버전과 관계없습니다. Roslyn 5.0이 C# 14까지 파싱합니다.

### 콘솔 (`nexacoder`)
```powershell
nexacoder                 # 지금 폴더에서 대화 (/help로 명령 목록)
nexacoder "첫 요청"        # 첫 요청을 보내면서 대화 시작
nexacoder -c              # 가장 최근 세션 이어하기
nexacoder -s 3f2a         # 저장된 세션 이어하기 (id 일부만 써도 됨)
nexacoder run "요청"       # 한 번 실행하고 종료. 끝까지 마치면 종료 코드 0 (run -c 로 이어서도 가능)
nexacoder init            # 저장소에 nexacoder.json 만들기
nexacoder sessions        # 저장된 세션 목록
nexacoder export-trajectories --passed   # 통과한 요청의 기록을 학습용 JSONL로 내보내기
nexacoder help            # 전체 도움말
```

| 옵션 | 뜻 |
|---|---|
| `-C`, `--root <폴더>` | 작업할 저장소 (기본: 지금 폴더) |
| `-m`, `--model <이름>` | 이번 실행에 쓸 모델 |
| `--base-url <주소>` | 이번 실행에 쓸 서버 (`/v1`까지) |
| `--add-dir <폴더>` | 이 폴더도 함께 엶(비교할 두 번째 프로젝트 등). 여러 번 쓸 수 있음 |
| `--config <파일>` | 설정 파일을 하나 더 읽음 |
| `-c`, `--continue` / `-s`, `--session <id>` | 최근 세션 / 지정한 세션 이어하기 |
| `--plan` | 계획 모드(읽기 전용)로 시작 |
| `-y`, `--yes` | 일반 읽기·수정·빌드·테스트 자동 승인 (거부·민감 작업·저장소 제한은 그대로) |
| `--goal`, `--check <조건>` | `run`에서 조건이 모두 맞을 때까지 이어 감. 맞으면 종료 코드 0 ([목표 모드](#목표-모드-goal)) |
| `--max-steps <n>` | 한 요청에서 모델을 부르는 최대 횟수 |

서버 주소와 모델은 환경 변수 `NEXACODER_BASE_URL`, `NEXACODER_MODEL`, `NEXACODER_API_KEY`, `NEXACODER_CONTEXT_WINDOW`로도 줄 수 있습니다. 사용자 설정 폴더(`~/.nexacoder`)는 `NEXACODER_USER_DIR`로 바꿉니다.

### 데스크톱 앱 (`nexacoder-desktop`)
```powershell
nexacoder-desktop                    # 마지막으로 연 폴더를 엶 (처음이면 폴더 선택 화면)
nexacoder-desktop C:\src\MyApp       # 이 폴더를 엶 (-C, --root 도 가능)
nexacoder-desktop C:\src\MyApp -c    # 가장 최근 세션 이어하기
```
화면과 키는 [데스크톱 앱](#데스크톱-앱)을 보세요.

## 테스트하기
확인할 것에 따라 명령이 다릅니다. 위에서부터 차례로 확인하면 문제가 어디 있는지 빨리 찾을 수 있습니다.

| 확인할 것 | 명령 | LLM 서버 |
|---|---|---|
| 서버에 연결되는지, 속도는 어떤지 | `nexacoder ping` | 필요 |
| 모델이 도구 호출을 제대로 하는지 | `nexacoder toolcheck` | 필요 |
| 모델이 그림을 보는지 | `nexacoder imagecheck` | 필요 |
| 모델의 코딩 실력 (0~100점) | `nexacoder eval` | 필요 |
| 저장소가 빌드되는지, 무엇으로 빌드하는지 | `nexacoder check` | 없어도 됨 |
| 저장소 테스트가 도는지 | `nexacoder check --test --filter OrderTests` | 없어도 됨 |
| 참조 찾기가 프로젝트를 제대로 읽는지 | `nexacoder projects` | 없어도 됨 |
| 참조 찾기 결과 | `nexacoder refs OrderService.Submit` (`src/Order.cs:42`도 가능) | 없어도 됨 |
| 분석 요청에 어떤 코드가 같이 가는지 | `nexacoder flow OrderService.Submit` (질문 문장도 가능) | 없어도 됨 |
| MCP 서버 연결과 도구 목록 | `nexacoder mcp` | 없어도 됨 |
| 회사 정책 파일 | `nexacoder policy`, 배포 전 검사는 `nexacoder policy <파일>` | 없어도 됨 |
| eval 작업 자체가 맞는지 | `nexacoder eval --check-tasks` | 없어도 됨 |

- `ping`은 서버의 모델 목록, 짧은 요청의 응답 시간과 속도(tok/s), 실제로 읽은 설정 파일(`Config:` 줄)을 보여줍니다. 서버가 실제로 쓰는 컨텍스트 크기도 물어보고, `llm.contextWindow`보다 작으면 경고합니다(`Context:` 줄. vLLM, SGLang, Ollama, LM Studio, llama-server).
- `check`는 에이전트의 `build`/`test` 도구가 보는 결과를 그대로 출력합니다. 새 PC나 새 저장소에서는 먼저 이것으로 빌드가 되는지 확인하세요.
- `eval`의 옵션과 채점 방식은 [모델 평가](#모델-평가-eval)에 있습니다.

### NexaCoder 자체 테스트
NexaCoder 코드를 고쳤다면 `build.ps1`로 빌드와 테스트를 한 번에 돌립니다. 테스트는 LLM 서버 없이 돌아갑니다(모델 응답은 테스트 안의 가짜 클라이언트가 대신합니다).
```powershell
.\build.ps1                           # 빌드 + 전체 테스트 + dist 복사
.\build.ps1 -TestFilter EditorTests   # 이름에 EditorTests가 들어간 테스트만 (클래스나 메서드 이름 일부)
.\build.ps1 -Vs2019Check              # VS 2019 컴파일러로 컴파일해서 C# 10 이상 문법이 섞였는지 검사
.\build.ps1 -SkipTests                # 테스트 없이 빌드만
```
Visual Studio에서는 **테스트 > 테스트 탐색기**에서 실행하고 디버깅할 수 있습니다.

| 테스트 클래스 | 보는 것 |
|---|---|
| `AgentTests`, `AutoCheckTests` | 에이전트 루프, 수정 후 자동 빌드 |
| `EditTests`, `FileTests`, `UndoTests` | 편집 매칭, 인코딩 유지, 되돌리기 |
| `CSharpToolTests`, `SemanticTests` | Roslyn 도구, 참조 찾기 |
| `BuildTests` | 빌드 도구 찾기, 빌드 출력과 테스트 결과 해석 |
| `LlmClientTests` | 서버 응답(스트림, 도구 호출, 추론) 해석 |
| `MentionTests`, `SessionTests`, `McpTests` | `@` 첨부, 세션 저장, MCP |
| `ExcelTests` | 엑셀 파일 읽기 |
| `SqliteTests` | SQLite 파일 읽기와 쓰기, 되돌리기 |
| `WordTests` | Word 문서 읽기 (Word가 있으면 한 번 실제로 엽니다) |
| `DesktopTests`, `EditorTests` | 데스크톱 화면 상태, 에디터로 열기 |
| `EvalTaskTests` | eval 작업과 채점 |
| `ProjectFileTests` | `.csproj`에 빠진 `.cs` 파일 |

## 사용법
### 자주 하는 일

| 하고 싶은 것 | 콘솔 (`nexacoder`) | 데스크톱 (`nexacoder-desktop`) |
|---|---|---|
| 코드 고치기, 질문하기 | 입력하고 `enter` | 같음 |
| 파일을 붙여서 묻기 | `@src/A.cs:40-80 이 부분 설명해줘` | 같음. `@`를 치면 파일 목록이 뜸 |
| 고치지 말고 계획만 | `/plan` (`/build`로 돌아옴), `--plan` | `tab` |
| 수정·명령 승인 | `y` 한 번, `a` 항상, `n` 거절 | `enter` 한 번, `a` 항상, `esc` 거절 |
| 묻지 않고 진행 | `-y`, `/permissions auto on` | `/auto on`, 사이드바 스위치 |
| 바뀐 것 보기 | `/changes`, `/diff` | 사이드바의 바뀐 파일, `/changes` |
| 되돌리기 / 다시 적용 | `/undo` / `/redo` | 같음 |
| 파일 하나만 되돌리기 | `/revert <파일>` | 오른쪽 **Modified Files**에서 파일에 마우스를 올리고 되돌리기 아이콘, 또는 `/revert <파일>` |
| 바뀐 줄을 에디터에서 열기 | - | diff 줄 번호 클릭. `/editor`로 에디터 선택 |
| 이어서 하기 | `nexacoder -c` | `nexacoder-desktop <폴더> -c`, `ctrl+l` |
| 컨텍스트 비우기 / 새 세션 | `/compact` / `/new` | 같음 (`ctrl+n`) |
| 저장소 설명 만들기 / 기억시키기 | `/init` / `/remember <메모>` | 같음 |
| 모델 바꾸기 | `-m <이름>` | `/model` |
| 답변의 최대 길이 | 설정 파일의 `llm.maxOutputTokens` | 같음 |

**요청을 잘 쓰는 법**:
- 클래스나 메서드 이름을 적으면 모델이 덜 헤맵니다: "`OrderService.Submit`에 null 체크 추가해줘".
- 볼 파일을 알면 `@`로 붙이세요. 모델이 찾아 읽는 단계가 줄어듭니다.
- 코드를 고치면 빌드는 자동으로 합니다. 테스트까지 원하면 "테스트도 돌려줘"라고 쓰세요.
- 긴 작업을 마치고 다른 작업으로 넘어가기 전에는 `/compact`나 `/new`로 컨텍스트를 비우세요.

### 대화 명령

| 명령 | 설명 |
|---|---|
| `/plan`, `/build` | 읽기 전용 모드로 전환, 다시 편집 허용 |
| `/undo` | 마지막 요청을 되돌림: 바꾼 파일을 복원하고 대화에서도 뺌 (반복 가능) |
| `/redo` | `/undo`로 되돌린 요청을 다시 적용 |
| `/changes` | 이 세션에서 바뀐 파일 목록 |
| `/diff [파일]` | 바뀐 내용을 diff로 보기 (세션 시작 전과 비교) |
| `/compact` | 지금까지의 대화를 요약해서 컨텍스트를 비움 |
| `/init` | 에이전트가 저장소를 살펴보고 `AGENTS.md`(빌드·테스트 방법, 구조, 규칙)를 씀 ([프로젝트 메모](#프로젝트-메모-agentsmd)) |
| `/add-dir <폴더>` | 다른 폴더도 함께 엶(비교할 두 번째 프로젝트 등). 읽기, 검색, 비교는 묻지 않고, 그곳의 파일을 고칠 때는 평소처럼 물음. 혼자 쓰면 연 폴더 목록(데스크톱은 폴더 고르기), `/add-dir remove <폴더>`는 닫기. 세션과 함께 저장됨 |
| `/remember <메모>` | `AGENTS.md`의 `## Notes`에 한 줄 추가. `--user`를 붙이면 모든 저장소에 적용되는 `~/.nexacoder/AGENTS.md`에 추가 |
| `/memory` | 모델이 `remember` 도구로 적은 메모(`.nexacoder/memory.md`) 보기. `/memory clear`는 지움 |
| `/skills` | 개발 스킬(C#, WPF, 윈폼, 직접 만든 것) 목록과 파일 위치 보기 ([개발 스킬](#개발-스킬)) |
| `/new` (`/clear`) | 새 세션 시작. 이전 세션은 저장된 채로 남음 |
| `/sessions`, `/resume <id>` | 저장된 세션 목록, 다른 세션으로 전환 |
| `/permissions` | 권한 기본값과 "always"로 허용한 것 보기, `forget <번호>`로 지우기 ([권한](#권한)) |
| `/web on`, `/web off` | 웹 조회(`web_fetch`, `web_search`) 켜기/끄기 ([웹 조회](#웹-조회-선택)) |
| `/computer on`, `/computer off` | 다른 프로그램의 창 읽기와 조작 켜기/끄기 ([창 읽기와 조작](#다른-프로그램의-창-읽기와-조작-선택)) |
| `/status` | 세션, 모드, 컨텍스트 사용량(대화 앞에 늘 붙는 규칙, 지침 파일, 도구 설명이 각각 몇 토큰인지도), 저장 파일 위치 |
| `/mcp` | MCP 서버 상태와 도구 목록. `/mcp start\|stop\|restart <이름>`은 서버 하나를 켜기, 끄기, 다시 켜기 ([MCP 서버](#mcp-서버-외부-도구)) |
| `/tools` | 마지막 요청에 보낸 도구와 보내지 않은 도구. `/tools all`이나 `/tools ask`(`change`, `run`, `research`, 묶음 이름)는 다음 요청 하나의 도구를 직접 고르고, `/tools auto`는 되돌림 |
| `/agent <찾을 내용>` | 서브에이전트에게 맡기고 보고만 받음. `review`, `edit`, 직접 만든 에이전트의 이름, 번호도 됨 ([서브에이전트](#서브에이전트-선택)) |
| `/goal <목표> --check <조건>` | 조건이 모두 맞을 때까지 요청을 이어 감 ([목표 모드](#목표-모드-goal)) |
| `/exit` | 종료 |

데스크톱 앱에는 `/auto`, `/model`, `/output`, `/editor`, `/open`, `/attach`, `/settings`, `/reload`가 더 있습니다([데스크톱 앱](#데스크톱-앱)).

Windows PowerShell 5.1은 파이프 출력 인코딩(`$OutputEncoding`)이 기본값 ASCII라서, 파이프로 프롬프트를 넘기면(`"..." | nexacoder run`) 한글이 `?`로 바뀝니다. 프롬프트는 인자로 넘기거나, 먼저 `$OutputEncoding = [Text.UTF8Encoding]::new($false)`를 실행하세요.

### 파일 첨부 (`@`)
요청에 `@경로`를 쓰면 그 파일을 읽어 요청과 함께 보냅니다. 모델이 먼저 찾아 읽을 필요가 없고, 바로 수정할 수 있습니다.

| 쓰는 법 | 보내는 것 |
|---|---|
| `@src/OrderService.cs` | 파일 (`read` 도구와 같은 형식, 줄 번호 포함) |
| `@OrderService.cs` | 저장소에 그 이름의 파일이 하나뿐이면 그 파일 |
| `@src/OrderService.cs:40-80`, `@src/OrderService.cs:40` | 그 줄부터 (끝 줄까지) |
| `@docs/주문.xlsx`, `@docs/주문.xlsx:5-40` | 엑셀 파일의 첫 시트를 표로 (그 행부터 끝 행까지) |
| `@docs/보고서.docx`, `@docs/보고서.docx:40-90` | Word 문서의 글 (그 줄부터 끝 줄까지) |
| `@data/shop.db` | SQLite 파일의 표 구조, 행 수, 첫 행 몇 개 |
| `@docs/화면.png` | 그림 (그림을 보는 모델일 때) |
| `@src/Services` | 폴더의 파일 목록 |
| `@"My Docs/설계 메모.md"` | 공백이 있는 경로 |
| `C:\Work\주문.xlsx 요약해 줘` | `@` 없이 붙여 넣은 전체 경로. 요청이 그 경로로 시작하거나 읽기, 비교, 분석 등을 부탁할 때 첨부합니다 |

- 경로 뒤에 붙은 조사나 문장 부호는 빼고 찾습니다: `@OrderService.cs를`, `(@A.cs)`.
- 코드 블록(\`\`\`)이나 \`백틱\` 안의 `@`, 메일 주소, 파일이 아닌 단어(`@Override`)는 무시합니다.
- 경로처럼 보이는데 없는 파일, 이름이 같은 파일이 여럿인 경우에는 보내지 않고 알려줍니다.
- 첨부는 한 요청에 10개까지이고, 모두 합쳐 남은 컨텍스트의 절반까지만 보냅니다. 넘치는 부분은 잘라서 보내고, 나머지는 모델이 `offset`으로 읽을 수 있다고 알려줍니다.
- 읽기 권한 규칙은 그대로 적용됩니다(`.env`와 키 파일 확인 등).
- 데스크톱 앱에서는 파일을 창에 끌어다 놓거나, 탐색기에서 복사해 붙여 넣거나, `ctrl+u`로 골라도 됩니다. 커서 자리에 `@경로`가 들어갑니다. 이렇게 직접 고른 파일은 저장소 밖에 있어도 읽을 때 묻지 않습니다(수정할 때와 거부 규칙은 그대로).
- 붙여 넣은 경로는 실제로 있는 파일이나 폴더일 때만 첨부합니다. 스택 추적이나 빌드 오류에 나온 경로, 코드 블록 안의 경로는 첨부하지 않습니다.
- 데스크톱 앱에서는 프로젝트 폴더를 열지 않아도 파일을 첨부하고 물어볼 수 있습니다. 이때 대화와 설정은 `~/.nexacoder/file-requests`에 저장하므로 문서가 있는 폴더에는 아무것도 만들지 않습니다.
- 컨텍스트가 차면 오래된 첨부부터 지웁니다. 도구 출력을 지울 때와 같은 방식입니다.

**엑셀 파일** (`.xlsx`, `.xlsm`, `.xltx`, `.xltm`): 엑셀이 없어도 읽고, 엑셀에서 열어 둔 파일도 읽습니다(저장된 내용까지). `@`로 붙이거나 모델이 `read`로 읽습니다.
- 행 번호와 열 이름은 엑셀과 같습니다. 날짜와 백분율은 보이는 대로, 수식은 저장된 값으로 보여 주고 수식 자체는 표 아래에 한 번씩 적습니다. 병합한 셀과 다른 시트(숨긴 시트 포함)도 알려 줍니다.
- 다른 시트나 범위는 모델이 `sheet` 인자로 읽습니다(`"주문!C5:H40"`). 요청에 시트 이름을 적어 주면 됩니다.
- 시트에 그린 도형과 연결선도 글로 보여 줍니다(어느 도형에서 어느 도형으로 이어지는지). 연결선이 도형에 붙어 있으면 `verified`, 위치만 보고 짐작한 것이면 `candidate`로 나눕니다. 모델이 `view: "diagram"`으로 읽으면 표 없이 도형만 더 자세히 봅니다.
- 시트 안의 그림(PNG, JPEG, 4장까지)은 그림을 보는 모델이 있을 때 설명으로 바꿔 줍니다. `@`로 붙인 파일이거나 대화 중인 서버로 보내는 그림이면 묻지 않습니다. 모델이 스스로 고른 파일의 그림을 다른 서버(`llm.visionModel`)로 보낼 때만 먼저 물어봅니다. 그림 자체는 세션에 저장하지 않습니다.
- 읽기만 합니다. 차트와 메모는 보이지 않고, `grep`은 엑셀 파일 안을 찾지 않습니다. 옛 형식(`.xls`, `.xlsb`)과 암호가 걸린 파일은 `.xlsx`나 `.csv`로 저장해야 합니다.

**그림** (`.png`, `.jpg`, `.gif`, `.bmp`, `.tif`): 그림을 보는 모델이면 `@`로 붙인 그림을 요청과 함께 보냅니다. 화면 캡처나 오류 창, 설계 그림을 보여 줄 때 씁니다.
- 모델이 그림을 보는지 따로 설정하지 않아도 됩니다. 이름에 `VL`이나 `vision` 같은 말이 있으면 바로 보내고, 아니면 처음 그림을 붙일 때 숫자를 그린 그림을 한 번 보내서 맞게 읽는지 봅니다. `llm.vision`을 `true`나 `false`로 적으면 시험하지 않고 그대로 따릅니다. `nexacoder imagecheck`는 같은 시험을 직접 해 봅니다.
- 그림을 보지 못하는 모델이면 보내지 않고 이유를 알려 줍니다. 그림을 보는 모델이 서버에 따로 있으면 `llm.visionModel`에 적으세요. 그 모델이 요청에 비추어 그림을 글로 설명하고, 그 글이 원래 모델에게 갑니다.
  ```jsonc
  { "llm": { "model": "qwen3-coder-30b", "visionModel": { "model": "qwen3-vl-8b" } } }
  ```
  - `llm`에서 다른 것만 적습니다. 서버가 다르면 `baseUrl`과 `apiKey`도 적습니다. **그림과 요청이 그 서버로 갑니다.** 그래서 저장소의 `nexacoder.json`에 적은 것은 무시합니다.
  - 작은 글씨나 색처럼 설명에서 빠지는 것이 있을 수 있습니다. 더 알아야 하면 무엇을 볼지 적어서 그림을 다시 붙이세요. 원래 모델이 그림을 보면(`llm.vision`) 이 모델은 쓰지 않습니다.
- 긴 쪽이 1600픽셀(`limits.imageMaxSide`)을 넘으면 줄여서 보냅니다. 1600x900 그림은 컨텍스트를 2,000토큰쯤 씁니다. 컨텍스트가 차면 오래된 그림부터 지웁니다.
- 그림은 대화에 남아 단계마다 다시 보내집니다. 오래된 vLLM은 요청 하나에 그림을 한 장만 받으므로, 여러 장을 쓰려면 서버를 `--limit-mm-per-prompt`로 띄우세요(지금 버전의 기본값은 999장).
- 데스크톱 앱에서는 화면 캡처(`win+shift+s`)를 `ctrl+v`로 바로 붙일 수 있습니다. 그림은 `.nexacoder/pasted`에 저장되고(git에는 올라가지 않음, 저절로 지워지지 않음), 보낸 그림은 요청 아래에 작게 보입니다. 누르면 그림 보기 프로그램으로 열립니다.
- 데스크톱 앱에서는 붙인 그림이 보내기 전에도 프롬프트 위에 작게 보이고, `×`로 뺄 수 있습니다. 모델이 그림을 보지 못하면 그 아래에 바로 이유가 나옵니다. 서버나 모델을 바꿨으면 `try again`을 누르세요. 그림을 본다고 확인한 모델은 기억해서 다음 실행부터 묻지 않습니다.
- 데스크톱 앱은 `.webp`, `.heic`, `.avif`도 PNG로 바꿔서 붙입니다(Windows에 그 형식의 코덱이 있을 때).
- 모델이 `read`로 그림을 직접 열지는 못합니다. MCP 도구가 돌려준 그림도 보내지 않습니다.

## 데스크톱 앱
`nexacoder-desktop.exe`는 콘솔판과 같은 에이전트, 같은 설정 파일(`nexacoder.json`), 같은 세션 저장소를 씁니다. 화면 구성은 OpenCode를 참고했습니다. 실행 방법은 [실행하기](#데스크톱-앱-nexacoder-desktop)에 있습니다.

폴더는 `ctrl+o`, 최근 폴더 목록(`ctrl+p` → "Open a recent folder")으로 바꾸거나, 폴더를 탐색기에서 창에 끌어다 놓아도 됩니다. 파일을 놓으면 요청에 붙습니다([파일 첨부](#파일-첨부-)). 아직 연 폴더가 없을 때 솔루션이나 프로젝트 파일(`.sln`, `.csproj` 등)을 놓으면 그 폴더를 엽니다.

**화면**:
- 가운데: 대화. 요청 옆 막대는 에이전트 색입니다(Build 파랑, Plan 보라).
  - 진행 과정(도구 호출과 그 사이의 추론)은 답변 사이마다 한 줄로 접혀 있습니다. 실행 중에는 지금 하는 일(`▸ 5 tool calls · read src/A.cs`)을, 끝나면 한 일(`▸ 16 tool calls: glob ×9, read ×3, grep ×2`)과 실패 수를 보여줍니다. 누르면 도구 호출이 펼쳐지고, 각 도구 호출을 누르면 결과 전체가 보입니다. `edit`/`write`는 바뀐 부분을 줄 번호가 붙은 diff로 보여줍니다. 승인 요청과 알림은 접히지 않습니다.
  - 모델의 추론(reasoning)은 "Thought" 한 줄로 접혀 있습니다. 누르면 펼쳐집니다(`agent.showReasoning`이 켜져 있으면 처음부터 펼침).
  - 답변의 마크다운(제목, 목록, 코드 블록, 표)을 그대로 렌더링하고, 마우스로 선택해서 Ctrl+C로 복사할 수 있습니다. 서식 없이 글자만 복사되고 줄 끝은 Windows 형식입니다. 앱의 다른 글 상자(요청, 도구 결과, 입력창)도 같습니다.
  - 코드 블록은 언어별로 색이 들어가고, 오른쪽 위 `copy`를 누르면 코드만 복사됩니다(줄 끝은 Windows 형식). 색은 코드 블록 첫 줄의 언어 이름(`` ```csharp ``)으로 정합니다.
    - C#은 NexaCoder가 쓰는 Roslyn 파서로 구문을 읽어서 키워드, 형식, 메서드, 문자열, 숫자, 주석, `#region` 같은 지시문을 구분합니다. 클래스 없이 문장 몇 줄만 있는 조각이나 아직 받는 중인 코드도 칠해집니다.
    - XML(csproj, XAML, config), JSON, YAML, PowerShell, bash, 배치 파일, SQL, Python, diff, C 계열(JavaScript, TypeScript, Java, C++, Go, Rust 등)도 칠합니다.
    - 언어 이름이 없거나 모르는 언어(`text`, `output` 등)는 색 없이 그대로 보여줍니다.
  - 요청에 `@`로 붙인 파일은 요청 아래에 칩으로 보입니다(경로와 줄 수). 찾지 못해 보내지 않은 파일은 노란색으로 이유를 보여줍니다. 저장된 세션을 다시 열어도 그대로 나옵니다.
  - 답변 끝 줄에 에이전트, 모델, 걸린 시간, 단계 수, 컨텍스트 사용량이 나옵니다.
  - 에이전트가 일하는 중에 보낸 요청은 프롬프트 위에 "queued"로 보이고, 지금 작업이 끝나면 차례로 보내집니다. `edit`을 누르면 프롬프트로 돌아옵니다. 작업을 멈추거나 오류가 나면 대기 중인 요청은 보내지 않고 프롬프트로 돌려놓습니다.
  - 작업 중에는 프롬프트 아래에 걸린 시간이 나옵니다. 창이 뒤에 있을 때 작업이 끝나면 작업 표시줄 단추가 깜박입니다.
- 엑셀 셀 복사(대용량): 프로젝트를 열고 셀 범위를 Ctrl+C/Ctrl+V 하면 4,096자 이상의 직사각형 탭 구분 표를 비동기로 분석해 행·열 수와 짧은 참조만 입력합니다. 빈 셀의 위치, 선행/후행 탭, 인용된 셀 줄바꿈을 유지하고 모델은 `clipboard_table_read`로 필요한 행만 읽습니다. 원본 엑셀/HTML/이미지를 읽거나 별도 파일로 저장하지 않습니다. 다만 조회한 데이터는 일반 대화/모델 컨텍스트에 포함될 수 있으므로 폐쇄망의 승인된 모델만 사용하세요. 메모리 첨부는 현재 세션에서만 사용 가능합니다. 표가 불규칙하거나 너무 크면 작은 범위로 나누어 복사하세요. Ctrl+Shift+V는 명시적 원문 붙여넣기입니다. 시나리오 생성은 기존 Emulator/TestBench MCP 승인·검증 절차를 그대로 따릅니다.
  - TestBench 시나리오용 행/열 근거, 명시된 방향 및 후보 초안의 원본 대조는 [복사 셀 시나리오 검증](docs/clipboard-scenario.md)을 참고하세요.
- 오른쪽 사이드바(`ctrl+b`): 세션 제목, 컨텍스트 사용량, 모델과 서버, 자동 승인 스위치, 웹 조회 스위치([웹 조회](#웹-조회-선택)), MCP 서버 상태(연결 수와 미설치·미적용·꺼짐도 표시), 바뀐 파일(+/- 줄 수, 누르면 diff), 설정 파일 위치. 창 너비가 좁으면 저절로 숨고, `ctrl+b`로 잠깐 띄울 수 있습니다.
- 우측 `MCP`는 서버가 없어도 표시합니다. 연결은 초록색, 시작 중은 노란색, 오류·실행 불가는 빨간색, 대기·꺼짐·미적용은 회색입니다. 문구로도 구분하며 내장 서버의 적용 설정 파일과 선택 출처를 표시합니다. `Details`는 `/mcp`와 같습니다. 상태 확인만으로 서버를 시작하지 않습니다. 이미 알려진 연결 종료는 자동으로 반영하며 별도 네트워크 상태 검사나 설비 연결 확인은 아닙니다.
- MCP 항목의 이름 또는 `Settings`를 클릭하면 전용 설정창이 열립니다. SVN은 작업 복사본을 확인하고 실행 파일을 지정하며, PLC/SECS는 공용 설치 폴더 및 활성화 설정과 개별 YAML, 일반 MCP는 stdio 명령·인수·작업 폴더 또는 HTTP 주소 및 타임아웃을 편집합니다. 개인 설정과 프로젝트별 YAML 범위를 구분하며, 저장 대상과 실제 적용 우선순위를 표시합니다.
- NexaOps.Work (NexaTestBench)도 `testbench` MCP로 등록됩니다. MCP 지원 패키지의 `NexaTestBench.Console.exe`(이전 패키지는 `NexaTestBench.Cli.exe`)와 `NexaTestBench.Mcp.v1`을 설치하고, 자동 발견되지 않으면 우측 TestBench Settings에서 실행 파일을 지정하세요. 기본은 열린 프로젝트 범위의 프로필 목록·검증·시나리오 계획·Framework 워크플로우 내보내기·결과·리플레이 미리보기만 허용하며 별도 서비스/포트/Node.js는 필요하지 않습니다.
- TestBench의 `Allow validated local draft creation`과 `Allow local simulator scenario runs`는 별도 개인 설정입니다. 둘 다 기본 꺼짐이며 리로드 후 적용됩니다. 실행은 서버가 허용한 로컬 루프백 시뮬레이터에 한정되며 MCP 호출 승인 절차도 유지합니다. 실설비 조작 도구를 제공하지 않습니다. `nexacoder mcp` 또는 우측 Details로 연결과 도구를 확인하세요.
- TestBench MCP의 `tb_import_native`, `tb_validate_draft`, `tb_diagnose`, `tb_retest_plan`은 읽기 전용입니다(서버에서 지원하는 경우). `tb_run_retest`는 로컬 실행 설정을 켠 후에만 노출하며, `confirm`과 `resetConfirmed`가 모두 true여야 합니다. 매번 상세 인수를 보여 주고 별도 사용자 승인을 받습니다. 기존 Allow 규칙이나 Always 승인으로 재시험을 자동 실행하지 않으며, 실패·불명 상태는 재전송하지 않고 먼저 결과를 확인해야 합니다.
- 그룹 시나리오는 `tb_plan`에서 미리 본 뒤 `tb_run_start` 또는 `tb_run_retest`에 `group` 또는 `ungrouped: true`, 정확한 `scenario`, 64자리 소문자 16진수 `planFingerprint`, `confirm: true`, `resetConfirmed: true`를 전달합니다. `skipScenarioIds`가 있다면 미리 본 목록과 일치해야 합니다. 그룹 실행은 매번 사용자가 전체 인수를 확인하고 별도로 승인하며, 한 번에 한 사례만 실행합니다. 서버가 현재 세션의 미리보기·사례 지문 일치를 다시 검증합니다. 그룹 인수가 없는 기존 단건 실행 권한은 유지됩니다.
- `Save settings`는 기존 JSON/YAML의 데이터 형식을 유지하고 다른 설정 값은 보존합니다(주석/서식은 정규화될 수 있어 원본 파일을 개인 설정 폴더에 백업합니다). 저장하기 전에 적용 우선순위, 외부 수정과 설정값을 검증하며 연결을 시작하거나 중지하지 않습니다. `Reload project (all MCP)`를 별도로 누르면 경고 후 프로젝트 전체를 다시 열므로 다른 MCP 서버도 재시작될 수 있습니다.
- `/mcp`: MCP 서버마다 상태, 실행하는 명령, 문제가 있으면 그 이유, 도구 목록을 카드로 보여 줍니다. 카드의 버튼으로 서버를 켜고, 끄고, 다시 켭니다. 카드는 서버 상태가 바뀌면 저절로 바뀝니다.
- 서버 확인: 폴더를 열면 서버에 모델 목록(`GET /models`)을 물어봅니다. 서버가 응답하지 않거나 설정한 모델 이름이 서버에 없으면 바로 알려주고, 사이드바에 상태(연결됨/모델 없음/응답 없음)를 표시합니다. `/model`(또는 사이드바의 "Change model")은 서버에 있는 모델 중에서 고릅니다. 이번 실행에만 적용되며, 계속 쓰려면 `llm.model`을 설정 파일에 적습니다.
- 아래 상태 줄: 폴더와 git 브랜치.

**키**:

| 키 | 동작 |
|---|---|
| `enter` / `shift+enter` | 보내기 / 줄 바꿈 |
| `tab` | Build ↔ Plan 전환 |
| `esc` | 작업 중지 (포커스가 어디에 있든) |
| `↑` `↓` (빈 프롬프트에서) | 이전에 보낸 요청 |
| `/` | 명령 목록이 뜸. `tab`으로 완성, `enter`로 실행. 한글 입력 상태로 쳐도 알아들음(`/ㅡ체` → `/mcp`) |
| `@` | 파일 목록이 뜸. 이름이나 경로 일부를 치면 좁혀지고, `tab`/`enter`로 완성. 폴더를 고르면 그 안으로 이어짐. 파일이 많으면 뒤에서 찾으므로 입력이 멈추지 않음 |
| `ctrl+p` | 명령 팔레트 (검색해서 실행) |
| `ctrl+n` / `ctrl+l` | 새 세션 / 저장된 세션 목록 |
| `ctrl+o` | 다른 폴더 열기 |
| `ctrl+u` | 요청에 붙일 파일이나 그림 고르기 (여러 개 가능) |
| `ctrl+v` | 탐색기에서 복사한 파일이나 화면 캡처(`win+shift+s`)면 요청에 붙이기, 글자면 그대로 붙여 넣기 |
| `ctrl+b` | 사이드바 보이기/숨기기 |
| `ctrl+=` / `ctrl+-` / `ctrl+0`, `ctrl+휠` | 글자 크기 크게 / 작게 / 원래대로 |

**승인**: 수정이나 명령에 승인이 필요하면 diff와 함께 카드가 뜹니다. 카드의 버튼에 포커스가 있을 때 `enter`는 한 번 허용, `a`는 항상 허용이고, `esc`는 어디서든 거절입니다. 거절하기 전에 이유를 적으면 모델에게 전달됩니다. 다음 요청을 입력하는 중에 카드가 뜨면 포커스를 가져가지 않으므로, 치던 글자가 승인으로 처리되지 않습니다. 그때는 카드를 클릭해서 답하세요.

**에디터로 열기**: 바뀐 파일이나 diff 줄을 누르면 Visual Studio나 VS Code에서 그 파일의 그 줄이 열립니다.
- diff의 줄 번호를 누르거나 diff 줄을 두 번 누르면 그 줄로 갑니다. 지운 줄은 지금 그 자리(뒤따르던 줄)로 갑니다. 승인 카드의 diff에서도 됩니다.
- `read`, `outline`, `edit`, `write` 같은 도구 줄에 마우스를 올리면 오른쪽에 `open ↗`이 나옵니다. 수정한 도구는 처음 바뀐 줄로 갑니다.
- 사이드바의 바뀐 파일(마우스를 올리면 `↗`), `/changes`의 파일 이름, 요청 아래의 `@` 칩도 누르면 열립니다. `@파일:40-80`으로 붙였으면 40번 줄로 갑니다.

어느 에디터로 열지는 `/editor`로 고릅니다. 인자 없이 치면 이 PC에 있는 에디터 목록이 뜹니다.

| `/editor` | 여는 곳 |
|---|---|
| `auto` (기본) | 이 프로젝트를 연 Visual Studio가 떠 있으면 거기, 없으면 VS Code, 그다음 Visual Studio, Notepad++, Windows 기본 앱 순 |
| `vs` | 떠 있는 Visual Studio(이 프로젝트를 연 것 먼저). 없으면 가장 새 버전을 폴더의 `.sln`과 함께 띄웁니다(처음 뜰 때는 1분쯤 걸릴 수 있음) |
| `vs2019`, `2022` ... | 그 버전의 Visual Studio만 |
| `code`, `npp` | VS Code, Notepad++ (설치되어 있을 때) |
| `system` | 파일 형식에 연결된 Windows 기본 앱. 줄로는 가지 않습니다. 실행되는 파일(`.exe`, `.bat`, `.ps1`, `.lnk` 등)은 실행하지 않고 메모장으로 엽니다 |
| `{file}`이 들어간 명령 | 그 명령을 실행합니다. `{line}`(줄, 없으면 1), `{folder}`(열린 폴더)도 씁니다. `{file}`과 `{folder}`는 따옴표로 감싸서 넣습니다 |

```text
/editor vs2019
/editor "C:\Tools\JetBrains\Rider\bin\rider64.exe" --line {line} {file}
```
Visual Studio는 vswhere와 기본 설치 폴더(2017~2026)에서 찾고, 떠 있는 Visual Studio는 COM(실행 중 개체 테이블)으로 찾아 그 창에서 파일을 열고 줄로 옮깁니다. Visual Studio에 대화 상자가 떠 있으면 응답하지 않으므로 그렇다고 알려줍니다. 고른 에디터는 사용자별 `~/.nexacoder/desktop.txt`(`editor=`)에 저장됩니다. 실행할 프로그램을 정하는 값이라 저장소의 `nexacoder.json`에는 두지 않습니다.

**명령**: 콘솔판의 명령에 더해 `/auto [on|off]`(자동 승인), `/web [on|off]`(웹 조회), `/computer [on|off]`(다른 프로그램의 창 읽기와 조작), `/model [이름]`(모델 바꾸기), `/output [토큰 수|default]`(이번 실행에서 쓸 답변의 최대 길이), `/editor [이름]`(파일을 열 에디터), `/open [폴더]`, `/settings`(프로그램 옆 `nexacoder.json` 열기), `/reload`(설정 다시 읽기), `/help`가 있습니다. `/undo`를 하면 되돌린 요청이 프롬프트에 다시 들어가서, 고쳐서 다시 보낼 수 있습니다.

에이전트가 일하는 중에 창을 닫으면 먼저 묻고, 에이전트를 멈춘 뒤(실행 중인 빌드와 명령도 끝냄) 마지막 단계를 저장하고 닫습니다.

최근 폴더, 사이드바 표시 여부, 창 크기와 위치, 글자 크기, 에디터, 그림을 본다고 확인한 모델은 `~/.nexacoder/desktop.txt`에 저장됩니다. 예상하지 못한 오류는 `~/.nexacoder/desktop-errors.log`에 기록됩니다.

## 설정 파일
아래 순서로 읽고, 뒤에 읽은 값이 앞의 값을 덮어씁니다.

1. `nexacoder.exe`가 있는 폴더의 `nexacoder.json`: 이 PC의 모든 저장소에 쓰는 기본값. 서버 주소와 모델 이름은 여기에 두면 편합니다.
2. `%USERPROFILE%\.nexacoder\config.json`: 사용자별 설정. 환경 변수 `NEXACODER_USER_DIR`로 폴더를 바꿀 수 있습니다(사용자 지침 파일도 그 폴더에서 읽습니다).
3. 저장소의 `nexacoder.json`(`nexacoder init`으로 생성): 저장소별 설정.
4. `--config <파일>`, 그다음 환경 변수 `NEXACODER_BASE_URL`, `NEXACODER_MODEL`, `NEXACODER_API_KEY`, `NEXACODER_CONTEXT_WINDOW`.

설정이 어디에도 없으면 처음 실행할 때 `nexacoder.exe` 옆에 `nexacoder.json`을 만들어 줍니다. `baseUrl`과 `model`만 고치면 됩니다(서버가 키를 요구하면 `apiKey`도). 이 파일은 `"autoApprove": false`로 만들어집니다. 신뢰하는 저장소에서 일반 읽기·수정·빌드·테스트를 자동 승인하려면 직접 `true`를 선택할 수 있습니다. 명령·MCP·웹·외부 폴더와 민감 파일은 별도 권한이 필요합니다. 폴더에 쓸 권한이 없으면 만들지 않고 위치만 알려줍니다. 실제로 읽은 파일은 `nexacoder ping`과 대화 모드 시작 화면의 `Config:` 줄에 나옵니다. 전체 옵션과 기본값은 `nexacoder.example.json`에 있습니다.

**YAML로 쓰기**: 같은 자리에 `nexacoder.yaml`(또는 `.yml`)을 두어도 됩니다. 예는 [nexacoder.example.yaml](nexacoder.example.yaml)에 있습니다.
- 같은 폴더에 `.json`도 있으면 `.json`만 읽고, 읽지 않은 파일을 알려 줍니다. `--config 파일.yaml`로도 줄 수 있습니다.
- 틀린 곳은 파일과 줄 번호로 알려 줍니다. 앵커(`&`), 별칭(`*`), 태그(`!`), 같은 키를 두 번 쓰는 것은 받지 않습니다.
- 다중 모델 역할 설정은 [nexacoder.multi-model.example.yaml](nexacoder.multi-model.example.yaml)을 참고하세요. 기본 모델, 막혔을 때 사용할 모델, 이미지 모델, 보조 에이전트 모델을 개인 설정에서 각각 지정합니다. 실제 서버가 제공하는 모델 ID·주소·컨텍스트를 확인한 뒤 필요한 역할만 사용하세요(저장소 설정에서는 보조 모델 엔드포인트를 설정할 수 없습니다).
- Settings > Models에서 선택할 개인 모델 목록은 [models.example.json](models.example.json) 형식입니다. 새 목록에만 `%USERPROFILE%\.nexacoder\models.json`으로 복사하고, 기존 목록은 덮어쓰지 말고 필요한 항목을 추가하세요. 자세한 내용은 [설정 안내](docs/general-settings.md)를 참고하세요.

**모델별 프로필** (`agent.modelProfiles`): 모델 이름마다 프로필을 정합니다. 값은 `auto`, `small`, `full`, `gpt-oss`입니다.
- 이름을 그대로 쓰거나 `"*qwen3-8b*"`처럼 `*`를 씁니다. 그대로 쓴 이름이 `*`보다 먼저이고, `agent.profile`에 `auto`가 아닌 값을 쓰면 그 값이 가장 먼저입니다.
- `gpt-oss`(gpt-oss-20b의 기본)는 도구와 규칙을 모두 주면서, 작은 모델에게 주는 코드 위치와 실패 추적 힌트를 함께 줍니다. 서버 설정은 바꾸지 않습니다.
- `agent.semanticRequestHints`(기본 `auto`: `small`과 `gpt-oss`에서만): 요청에 `형식.메서드`가 있으면 그 메서드를 부르는 곳을 컴파일러로 찾아 요청 앞에 붙입니다.

**API 키**: 서버를 `--api-key`로 띄웠거나(vLLM, SGLang, llama-server) 게이트웨이를 거친다면 키가 필요합니다. `nexacoder.exe` 옆의 `nexacoder.json`(데스크톱 앱의 `/settings`가 여는 파일)이나 `~/.nexacoder/config.json`의 `llm`에 넣습니다.
```json
"llm": {
  "baseUrl": "http://gpu01:8000/v1",
  "apiKey": "서버의 키",
  "model": "qwen3-coder"
}
```
- 키는 요청마다 `Authorization: Bearer <키>` 헤더로 보냅니다. 키가 필요 없는 서버라면 `null`로 둡니다.
- 파일에 키를 적지 않으려면 `"apiKey": "${MY_LLM_KEY}"`처럼 환경 변수 이름을 쓰거나, 환경 변수 `NEXACODER_API_KEY`에 넣습니다. 적은 환경 변수가 없으면 경고가 나옵니다.
- 저장소의 `nexacoder.json`에 적은 키는 무시합니다. 저장소를 받는 사람 모두가 볼 수 있기 때문입니다.
- 저장소의 `nexacoder.json`이 `baseUrl`을 다른 서버로 바꾸면 키를 그 서버에 보내지 않고 경고를 보여줍니다. 저장소 파일이 키를 엉뚱한 서버로 보내지 못하게 하려는 것입니다. 그 서버에 키를 쓰려면 자기 설정 파일의 `baseUrl`도 그 서버로 맞추세요.
- 키가 들어갔는지는 `nexacoder ping`의 `Key:` 줄로 확인합니다. 키 자체는 보여주지 않습니다.

## LLM 서버
| 서버 | 실행 | baseUrl |
|---|---|---|
| llama.cpp | `llama-server -m model.gguf --jinja -c 32768` | `http://127.0.0.1:8080/v1` |
| Ollama | `OLLAMA_CONTEXT_LENGTH=32768 ollama serve` | `http://127.0.0.1:11434/v1` |
| vLLM | `vllm serve <model> --enable-auto-tool-choice --tool-call-parser hermes` | `http://127.0.0.1:8000/v1` |
| SGLang | `python -m sglang.launch_server --model-path <model> --context-length 32768 --tool-call-parser qwen3_coder` | `http://127.0.0.1:30000/v1` |
| oMLX (Mac) | `omlx serve --model-dir ~/models` | `http://127.0.0.1:8000/v1` |

tool calling을 학습한 코딩 모델(Qwen3-Coder, Qwen2.5-Coder, gpt-oss 등)을 권장합니다. `contextWindow`는 서버에 설정한 값과 반드시 같아야 합니다.

**샘플링 값**: `temperature`, `topP`, `topK`, `repetitionPenalty`를 설정에 적지 않으면 모델 이름을 보고 모델 제작사가 권하는 값을 보냅니다. 작은 모델일수록 이 값에 민감합니다. Qwen3 계열은 greedy(temperature 0)로 돌리면 같은 말을 되풀이하기 쉽습니다.

| 모델 이름에 든 말 | temperature | top_p | top_k | repetition_penalty |
|---|---|---|---|---|
| Qwen3-Coder, Qwen2.5-Coder | 0.7 | 0.8 | 20 | 1.05 |
| Qwen3 (instruct) | 0.7 | 0.8 | 20 | |
| Qwen3 (thinking), QwQ | 0.6 | 0.95 | 20 | |
| gpt-oss | 1.0 | 1.0 | | |
| DeepSeek-V4.1-Flash-1214 | 1.0 | 1.0 | | |
| DeepSeek-V4.1 (날짜 없는 이름) | 1.0 | 0.95 | | |
| GLM-5.3-Flash | 1.0 | 0.95 | | |
| Muse Glimmer (1.0, 1.5) | 1.0 | 0.95 | 64 | |
| Llama 3, Llama 4 | 0.6 | 0.9 | | |
| Devstral | 0.15 | | | |
| Gemma | 1.0 | 0.95 | 64 | |
| Gemini | 보내지 않음 | | | |
| 그 밖 | 0.2 | | | |

- 적은 값이 우선하고, `null`로 적으면 그 값을 보내지 않습니다(서버 기본값). 지금 쓰는 값은 `nexacoder ping`의 `Sampling:` 줄로 확인합니다.
- `top_k`, `repetition_penalty`를 모르는 서버가 400으로 거절하면 그 둘을 빼고 다시 보냅니다.
- gpt-oss는 도구 호출 사이의 추론(`reasoning`)을 다음 요청에 돌려받아야 잘 이어갑니다. 모델 이름이 gpt-oss면 자동으로 보내고, `llm.sendReasoning`(`true`/`false`)으로 바꿀 수 있습니다.
- 이 표와 아래 모델별 설정은 `model`에 적은 이름으로 정해집니다. 서버를 `--served-model-name my-model`처럼 띄우면 알아보지 못하니 `glm-5.3-flash`처럼 모델을 알 수 있는 이름을 쓰세요.

**최대 출력 토큰**: 한 번에 받을 답변의 최대 길이입니다. 설정 파일(`nexacoder.yaml` 또는 `nexacoder.json`)의 `llm.maxOutputTokens`에 적고, 적지 않으면 25,000입니다. 파일을 고친 뒤 `/reload`를 하면 바뀝니다. `/output 8192`, `/output 16k`는 이번 실행에서만 바꾸며 저장하지 않습니다.
- 실제로 요청하는 길이는 `contextWindow`에서 대화를 뺀 자리까지입니다. 대화를 위해 비워 두는 자리는 따로 있어서(`contextWindow`가 32,768 이하면 4,096, 32,768에서 생각하는 모델은 8,192, 그보다 크면 4분의 1까지) 25,000으로 두어도 대화 자리가 줄지 않습니다.
- 서버가 자리가 없다고 거절하면 짧은 길이로 다시 요청합니다.

**Seed**: 모든 요청에 `seed` 42를 보냅니다. 같은 질문에 되도록 같은 답이 나오게 하는 값입니다(서버가 여러 요청을 함께 처리하면 조금 다를 수 있습니다). 같은 요청을 다시 보낼 때는 43, 44로 올려 같은 실패가 되풀이되지 않게 합니다. `"seed": null`이면 보내지 않습니다. Google, DeepSeek, Z.ai의 공식 서버는 이 값을 안내하지 않아서 보내지 않습니다.

**DeepSeek V4.1 Flash**: 이름에 `deepseek-v4.1`, `deepseek-4.1` 또는 `deepseek-flash`가 있으면 자동으로 맞춥니다.
- 이전 답변의 생각 내용(`reasoning_content`)을 모두 돌려보냅니다. 공식 서버는 이것이 빠지면 400 오류를 냅니다. 대화 자리가 모자라면 오래된 생각부터 지웁니다.
- 생각하는 정도는 DeepSeek 공식 서버의 기본값과 같은 75로 보냅니다. vLLM은 같은 `high`를 50으로 읽어서 숫자로 보냅니다. `reasoningEffort`에 `low`, `high`, `max`나 1~100을 적어 바꿉니다.
- vLLM은 0.31.0 이상에서 `--tokenizer-mode deepseek_v41 --tool-call-parser deepseek_v41 --enable-auto-tool-choice --reasoning-parser deepseek_v41`로 띄웁니다. 도구 호출이 본문에 `<｜DSML｜ ...>`로 섞여 와도 읽습니다.
- 공식 서버를 쓸 때는 `"baseUrl": "https://api.deepseek.com"`, `"model": "deepseek-flash"`이고 `contextWindow`는 1048576까지 됩니다. 코드와 대화가 DeepSeek으로 갑니다.

**GLM-5.3-Flash (SGLang)**: 이름에 `glm-5.3`이나 `glm-5-3`이 있으면 자동으로 맞춥니다.
```bash
python -m sglang.launch_server --model-path zai-org/GLM-5.3-Flash --served-model-name glm-5.3-flash \
  --tool-call-parser glm47 --reasoning-parser glm45 --host 0.0.0.0
```
- 이 모델은 생각을 끌 수 없습니다. 도구와 함께 `enable_thinking: false`를 받으면 SGLang이 답을 끝내지 못하고 최대 길이까지 씁니다([SGLang 이슈 48336](https://github.com/sgl-project/sglang/issues/48336)). 그래서 NexaCoder는 이 값을 보내지 않고, `extraBody`에 적혀 있어도 뺍니다.
- 생각하는 정도는 `high`로 보냅니다. 모델의 기본값 `max`는 제작사가 답변 길이 65,536으로 측정한 설정이라, 25,000에서는 생각하다 끊길 수 있습니다. `reasoningEffort`를 `low`나 `max`로 적어 바꿉니다.
- 코딩에 권장되는 대로 이전 답변의 생각 내용을 모두 돌려보냅니다(`clear_thinking: false`).
- 이름만으로 그림을 보는 모델로 알고 첨부한 그림을 보냅니다. 끄려면 `"vision": false`입니다.
- 답이 `!!!!`로만 나오면 서버 쪽 문제입니다. SGLang 0.5.23에서 알려진 오류([이슈 48964](https://github.com/sgl-project/sglang/issues/48964))이거나 받은 모델 파일이 깨진 경우입니다. NexaCoder는 이런 답을 받으면 바로 멈춥니다.

**Muse Glimmer (Meta)**: 이름에 `muse-glimmer`가 있으면 1.0과 1.5 모두 자동으로 맞춥니다.
- 이 모델은 생각을 끌 수 없습니다. 생각하는 정도는 Meta가 코딩에 권하는 `high`로 보냅니다. 1.5의 기본값 `xhigh`는 더 오래 생각해서 작은 컨텍스트에서는 답을 쓸 자리가 모자랄 수 있습니다. 느리면 `reasoningEffort`를 `medium`이나 `low`로 적으세요. 1.5가 모르는 값(`none`, `max` 등)은 오류가 나므로 가장 가까운 값으로 바꿔 보냅니다.
- 한 요청 안에서는 이전 단계의 생각 내용을 돌려보냅니다. 끝난 요청의 생각은 자리만 차지하므로 보내지 않습니다.
- vLLM은 1.5를 `--tool-call-parser muse --reasoning-parser muse --enable-auto-tool-choice`로 띄웁니다. 1.0은 두 이름이 `muse_glimmer`입니다. SGLang은 둘 다 `muse`입니다.
- 이 옵션이 없으면 생각, 답, 도구 호출이 `to=self...assistant to=user...`처럼 한 덩어리로 옵니다. NexaCoder가 나눠서 읽지만, 옵션을 켜는 편이 정확합니다.
- 그림을 보는지는 서버와 변환한 모델 파일에 따라 다릅니다. 첫 그림을 붙일 때 시험해서 알아내며, `nexacoder imagecheck`로 미리 확인할 수 있습니다.

**oMLX**: Mac에서 MLX 형식 모델을 실행하는 서버입니다.
- `model`에는 모델 폴더 이름이나 관리 화면에서 정한 별칭을 적습니다. 별칭을 쓸 때는 `muse-glimmer`처럼 모델을 알 수 있는 이름이어야 위의 설정이 자동으로 맞춰집니다.
- 다른 PC에서 접속하려면 `omlx serve --model-dir ~/models --host 0.0.0.0 --api-key <키>`로 띄웁니다. 키가 없으면 oMLX가 시작하지 않습니다. 키는 NexaCoder를 쓰는 PC의 환경 변수에 넣고, 설정에는 `"apiKey": "${OMLX_API_KEY}"`처럼 변수 이름만 적으세요.

**SGLang**:
- `--tool-call-parser`는 모델에 맞춰 고릅니다. Qwen3-Coder는 `qwen3_coder`, Qwen2.5-Coder와 Qwen3는 `qwen25`, gpt-oss는 `gpt-oss`, GLM-5.3-Flash는 `glm47`입니다. 이름은 SGLang 버전마다 다를 수 있으니 `--help`로 확인하세요.
  - 이 옵션이 없으면 도구 호출이 본문 텍스트로 옵니다. NexaCoder가 그 텍스트도 읽지만, 옵션을 켜는 편이 정확합니다. `nexacoder toolcheck`가 어느 쪽이 맞는지 알려줍니다.
- 생각(thinking) 모델은 `--reasoning-parser qwen3`(또는 `deepseek-r1`)을 붙이면 생각 내용이 답변과 분리돼서 옵니다.
- `model`은 `--served-model-name`으로 정한 이름(없으면 `--model-path` 값)입니다. `nexacoder ping`이 서버의 모델 목록을 보여줍니다.
- 다른 PC에서 접속하려면 서버를 `--host 0.0.0.0`으로 띄우세요(기본값은 `127.0.0.1`).

vLLM에서 gpt-oss를 쓸 때 나는 오류는 [문제 해결](#문제-해결)을 보세요.

**Google AI (Gemini)**: 사내 서버 대신 Google AI Studio의 Gemini로도 시험할 수 있습니다. 코드와 대화가 Google로 가니 회사 코드에는 쓰지 마세요.
```json
"llm": {
  "baseUrl": "https://generativelanguage.googleapis.com/v1beta/openai",
  "apiKey": "${GEMINI_API_KEY}",
  "model": "gemini-3.8-flash",
  "contextWindow": 128000,
  "maxOutputTokens": 16384,
  "temperature": null,
  "proxy": "system"
}
```
- 키는 AI Studio에서 만들고, 파일에 적지 말고 환경 변수 `GEMINI_API_KEY`에 넣습니다.
- 모델 이름은 데스크톱의 `/model`이나 `nexacoder ping`이 서버 목록에서 보여줍니다.
- Gemini 3 이후 모델은 도구 호출마다 서명(thought signature)을 붙여 보내고, 다음 요청에 그대로 돌려받아야 합니다. NexaCoder는 도구 호출에 붙어 온 필드를 그대로 돌려보내고 세션에도 저장합니다.
- `temperature`는 Gemini 3 이후 모델이 기본값(1.0)을 권하므로 보내지 않습니다(모델 이름이 gemini면 적지 않아도 같음). 생각(thinking)도 출력 토큰을 쓰므로 `maxOutputTokens`를 넉넉히 둡니다.
- 회사망처럼 프록시를 거쳐야 하면 `proxy`를 `"system"`이나 프록시 주소로 둡니다.

### Word 문서

`.docx`, `.docm`, `.dotx`, `.dotm`, `.doc`, `.dot`, `.odt`를 읽습니다. `@`로 붙이거나 모델이 `read`로 읽습니다. "보고서.docx에서 해결되지 않은 메모를 정리해 줘", "이 사양서와 코드가 맞는지 확인해 줘"처럼 쓰면 됩니다.

- PC에 설치된 Word를 COM 자동화로 실행해서 엽니다. 창은 뜨지 않고, 읽기 전용으로 열며, 매크로는 실행하지 않습니다. 다 읽으면 닫습니다.
- 보여 주는 것: 쪽수, 제목과 자동 번호, 표(병합한 셀 표시), 글상자, 머리글과 바닥글, 각주, 그림의 대체 텍스트, 메모(누가, 어디에, 답글, 해결 여부), 변경 내용 추적(`[+추가+]`, `[-삭제-]`).
- 문서를 Word에서 열어 둔 채로도 읽습니다. 마지막으로 저장한 내용을 읽고, 열려 있는 창은 건드리지 않습니다.
- 처음 읽을 때 Word를 켜느라 5~10초쯤 걸립니다. 같은 문서의 다음 부분은 바로 나옵니다.
- Word가 없는 PC에서는 `.docx` 계열만 파일에서 직접 읽습니다. 이때는 쪽수가 나오지 않고 자동 번호는 `-`로 보입니다.
- 암호가 걸린 문서는 열지 못하고 이유를 알려 줍니다. 100MB보다 큰 문서도 읽지 않습니다.
- 읽기만 합니다. `grep`은 Word 문서 안을 찾지 않습니다.

### SQLite 파일

`.db`, `.db3`, `.sqlite`, `.sqlite3` 같은 SQLite 파일을 읽고 고칩니다. 이름이 달라도 내용이 SQLite면 알아봅니다. Windows 10과 Windows Server 2016부터 들어 있는 엔진(`winsqlite3.dll`)을 쓰므로 따로 설치할 것이 없고, 인터넷이 없는 PC에서도 됩니다.

| 도구 | 하는 일 |
|---|---|
| `read` | 표, 뷰, 인덱스를 만든 SQL과 행 수, 첫 행 몇 개를 보여 줍니다. `sheet`에 표 이름을 주면 그 표의 행을 `offset`, `limit`으로 나눠 보여 줍니다. |
| `sqlite_query` | SELECT를 실행합니다. 파일을 읽기 전용으로 열어서 아무것도 바꾸지 못합니다. 계획 모드에서도 쓸 수 있습니다. |
| `sqlite_execute` | INSERT, UPDATE, DELETE, CREATE TABLE 등을 실행합니다. 없는 경로를 주면 새 파일을 만듭니다. |

"shop.db에서 납기가 지난 주문을 늦음으로 표시해 줘"처럼 말하면 됩니다. SQL 도구 두 개는 요청에 SQLite 파일이 나오거나 모델이 그런 파일을 읽은 뒤에만 모델에게 보냅니다. 다른 요청의 컨텍스트를 쓰지 않게 하려는 것입니다.

고칠 때는 다음 순서로 합니다.
1. SQL을 메모리에 만든 사본에서 먼저 실행합니다. SQL이 틀렸거나 고유 키, 외래 키에 어긋나면 파일을 건드리지 않고 이유를 모델에게 돌려줍니다.
2. 승인 창에 SQL과 함께 실제로 바뀌는 행을 표마다 전후로 보여 줍니다.
3. 승인하면 파일을 복사해 두고 트랜잭션 하나로 실행합니다. 중간에 실패하면 전부 취소됩니다. 사본은 만든 직후 원본과 행을 비교하고, 다르면 고치지 않습니다.
4. 저장을 확정하기 직전에 실제로 바뀐 행을 승인받은 내용과 비교합니다. 행의 키, 바뀌기 전 값, 새 값이 모두 같아야 확정하고, 하나라도 다르면 전부 취소하고 알려 줍니다. 승인을 기다리는 사이 다른 프로그램이 같은 수의 다른 행을 바꿔 놓은 경우도 여기서 걸립니다. 상관없는 행만 바뀌었으면 그대로 진행합니다.

`datetime('now')`나 `random()`이 든 SQL은 새 값이 실행할 때마다 달라지므로 어느 행인지만 비교합니다. 행을 고르는 조건에 들어 있어 매번 다른 행이 걸리면 취소합니다. `/undo`는 사본이 깨져 있으면 되돌리지 않고 지금 파일을 그대로 둡니다.

- `/undo`, `/redo`, `/diff`와 데스크톱의 변경 파일 목록은 다른 파일과 똑같이 동작하고, 바뀐 내용을 행으로 보여 줍니다.
- 다른 프로그램이 열어 둔 파일(WAL 방식 포함)도 읽고 고칩니다. 그 프로그램이 쓰는 중이면 5초까지 기다립니다.
- 64MB보다 큰 파일은 미리 실행해 보지 않고 SQL만 보여 줍니다. 200MB보다 큰 파일은 사본을 남기지 않아 `/undo`로 되돌릴 수 없고, 승인 창에 그렇게 적습니다.
- SQL 하나는 30초까지 실행합니다. 다른 파일을 여는 `ATTACH`와 `VACUUM INTO`는 막습니다.
- 암호화된 SQLite 파일(SQLCipher 등)은 열지 못합니다.

## 되돌리기
`/undo`는 요청 단위로 되돌립니다. 한 요청에서 파일 여러 개를 고쳤다면 모두 요청 전 상태로 돌아가고, 새로 만든 파일은 지워집니다.
- 어떤 파일을 어떻게 되돌릴지 먼저 보여줍니다.
- 요청과 답변도 대화에서 빠지므로, 모델은 되돌린 작업을 기억하지 않습니다. 요약된 요청이면 대화는 그대로 두고 "파일을 되돌렸다"는 메모를 모델에게 전달합니다.
- NexaCoder가 쓴 뒤에 사용자가 파일을 고쳤다면 "그 변경이 사라진다"고 경고하고 확인을 받습니다.
- `run_command`로 실행한 명령의 결과(패키지 설치 등)는 되돌리지 못하며, 그런 명령이 있었다면 목록으로 알려줍니다.
- `/redo`는 되돌리기 직전 상태를 그대로 다시 씌웁니다. 새 요청을 보내면 `/redo`는 더 이상 쓸 수 없습니다.
- 세션을 이어가도(`-c`) `/undo`는 그대로 쓸 수 있습니다. `/redo`는 프로그램을 끄면 사라집니다.
- 바뀐 파일의 원본은 `.nexacoder/backups`에 있습니다.

**파일 하나만 되돌리기**: 나머지 수정은 그대로 두고 고른 파일만 NexaCoder가 처음 고치기 전으로 돌립니다. 여러 요청에서 고친 파일도 한 번에 돌아가고, SQLite 파일도 됩니다.
- 창에서는 오른쪽 **Modified Files**의 파일에 마우스를 올리면 나오는 되돌리기 아이콘을 누릅니다. 파일을 눌러 diff를 본 뒤 그 위의 **Revert**를 눌러도 됩니다. **Revert all**은 목록의 파일을 모두 되돌리며, 먼저 확인을 받습니다.
- 명령으로는 `/revert src/A.cs`입니다. 경로의 일부만 써도 되고, 여러 파일이 맞으면 어느 것인지 묻습니다. `/revert all`은 모두 되돌립니다.
- 잘못 눌렀다면 바로 아래 나오는 **Put the changes back**을 누르거나 `/redo`를 씁니다. 다음 요청을 보내기 전까지 됩니다.
- 대화는 그대로 남고, 모델에게는 어느 파일을 되돌렸는지 알려 줍니다. 그래서 다음 요청에서 같은 수정을 다시 하지 않습니다.
- NexaCoder가 새로 만든 파일이면 지워집니다. NexaCoder가 쓴 뒤에 직접 고친 파일이면 먼저 확인을 받습니다.

## 세션과 컨텍스트
**저장**: 세션은 단계마다 `.nexacoder/sessions/<id>.json`에 저장됩니다. 프로그램이 도중에 꺼져도 마지막 단계까지 남습니다.
- 같은 폴더의 `<id>.jsonl`에는 모델에 보낸 모든 메시지가 기록됩니다(디버깅용). 답변 길이를 넘어 잘린 도구 호출은 받은 데까지 `cutOff`로 남습니다.
- `.nexacoder` 폴더는 자체 `.gitignore`가 있어서 git에 올라가지 않습니다. 오래된 세션은 이 폴더에서 직접 지우면 됩니다.

**이어하기**:
- `nexacoder -c`는 가장 최근에 쓴 세션을, `nexacoder -s <id>`는 지정한 세션을 이어갑니다. id는 일부만 써도 됩니다(예: 끝 4글자).
- `run`에도 쓸 수 있습니다: `nexacoder run -c "이어서 테스트도 고쳐줘"`.
- `/undo` 목록도 복원됩니다.
- 모델에게는 "그 사이 파일이 바뀌었을 수 있으니 다시 읽고 고치라"는 메모가 함께 전달됩니다.

**컨텍스트가 찰 때** (`llm.contextWindow` 기준):
1. 오래된 도구 출력(파일 내용, 검색 결과)을 지웁니다. 모델은 필요하면 도구를 다시 실행합니다.
   - 작은 모델이거나 대화에 남은 자리가 8,000토큰보다 적으면 지운 파일의 짧은 요지(멤버와 줄 번호, 무엇을 바꾸고 부르는지)를 그 자리에 남깁니다. 같은 파일을 처음부터 다시 읽는 일을 줄이려는 것입니다. `agent.readDigest`로 켜고 끕니다(`auto`, `on`, `off`).
2. 그래도 부족하면 모델에게 이전 대화를 요약하게 하고, 그 부분을 요약으로 바꿉니다. 요약에는 요청, 바꾼 파일, 알아낸 사실, 남은 작업이 들어갑니다.
   - 진행 중인 요청은 요약과 별도로 원문 그대로 남깁니다.
   - 최근 단계는 요약하지 않고 그대로 둡니다.
   - 대화에 쓸 자리가 8,000토큰보다 적으면, 코드를 바꾸는 요청을 처리하는 중에는 모델에게 요약을 시키지 않습니다. 바꾼 내용, 컴파일 여부, 마지막 시험 결과, 읽은 파일의 요지, 할 일 목록을 NexaCoder가 적어 그 자리에 넣습니다. 느린 모델은 요약 한 번에 2분이 넘게 걸렸고 내용은 거의 같았습니다. 분석 질문이나 이전 질문의 대화는 이때도 모델이 요약합니다. 모델이 알아낸 내용은 대화에만 있기 때문입니다. `agent.compaction`을 `"summary"`로 하면 늘 모델이, `"facts"`로 하면 자리가 넓어도 NexaCoder가 적습니다(기본 `"auto"`).
3. 요약에 실패하거나 `agent.compaction`이 `"drop"`이면 오래된 턴을 지웁니다.
4. 서버가 프롬프트가 길다고 거절하면, 오류에 적힌 토큰 수로 어림값을 바로잡고 줄여서 최대 세 번 다시 보냅니다. 방금 읽은 결과만으로도 넘치면 앞부분만 남기고, 필요한 부분을 나눠 읽으라고 모델에게 알려 줍니다.

`/compact`로 언제든 직접 요약할 수 있습니다. 긴 작업을 끝내고 다음 작업으로 넘어가기 전에 쓰면 좋습니다.

## 프로젝트 메모 (AGENTS.md)
세션이 바뀌면 모델은 이전 대화를 기억하지 못합니다. 매번 알려줘야 하는 것(빌드 방법, 규칙, 주의할 점)은 `AGENTS.md`에 적어 두세요. NexaCoder는 요청마다 아래 파일을 시스템 프롬프트에 넣고, 파일이 바뀌면 다음 요청부터 바뀐 내용을 씁니다.
- `~/.nexacoder/AGENTS.md`: 모든 저장소에 적용되는 내 지시(예: "답은 한국어로", "C# 9까지만 써").
- 저장소 루트의 `AGENTS.md`와 `CLAUDE.md`: 이 저장소의 지시. git에 올리면 팀이 함께 씁니다.

**만들기**: `/init`을 실행하면 에이전트가 README, 솔루션과 프로젝트 파일, 빌드 스크립트를 읽고 `AGENTS.md`를 씁니다. 무엇인지, 빌드·테스트·실행 명령, 폴더 구조, 규칙, 주의할 점이 들어갑니다.
- 이미 있으면 읽고 고치며, `## Notes`는 그대로 둡니다.
- Build 모드에서만 됩니다. 콘솔에서 바로 하려면 `nexacoder run /init`.
- 모델이 쓴 내용이니 한 번 읽어 보고 틀린 곳은 직접 고치세요.

**기억시키기**: `/remember <메모>`는 모델을 거치지 않고 `AGENTS.md`의 `## Notes` 아래에 `- 메모` 한 줄을 더합니다. 파일이나 섹션이 없으면 만듭니다.
```
/remember 빌드 확인은 build.ps1 -Vs2019Check로
/remember --user 답은 한국어로
```
- `--user`를 붙이면 `~/.nexacoder/AGENTS.md`에 더합니다.
- `/remember`만 입력하면 지금 읽는 파일 목록이 나옵니다. `/status`에도 나옵니다.
- 파일은 직접 고쳐도 됩니다. 모델이 요청마다 읽으니 꼭 필요한 것만 남기세요. 파일마다 6000자까지만 넣습니다.

**AGENTS.md가 없을 때**: 콘솔은 대화 모드를 시작할 때 `/init`을 권하는 줄을 보여주고, 데스크톱 앱은 폴더를 처음 열 때 "Write AGENTS.md (/init)" 단추가 달린 안내를 보여줍니다. 단추를 누르면 `/init`이 실행됩니다. `CLAUDE.md`만 있어도 안내하지 않습니다.

**자동 메모 (`.nexacoder/memory.md`)**: 모델은 `remember` 도구로 다음 세션에 필요한 사실을 직접 적습니다.
- 적는 것: 빌드·테스트·실행 방법, 저장소의 규칙, 일하다 부딪힌 함정, 사용자가 늘 그렇게 하라고 한 것. 한 번에 한 줄(300자까지)입니다.
- 적지 않는 것: `AGENTS.md`에 이미 있는 내용, 지금 하는 작업의 상태나 다음 할 일.
- 중복 메모는 저장하지 않습니다. `replaces`로 틀린 메모를 수정할 수 있습니다. 프로젝트별 로컬 저장 한도는 64,000자이고 한 메모는 300자입니다. 저장이 겹치면 실패를 알리고 기존 파일을 직접 덮어쓰지 않습니다.
- 요청마다 관련 단어와 최근 메모를 기준으로 필요한 메모만 선택합니다. 별도 임베딩 서버나 외부 검색 서비스 없이 로컬에서 처리하며 프롬프트에는 최대 4,000자(작은 컨텍스트에서는 더 적게)만 포함합니다. 저장된 사실은 권한이나 최신 사용자 지시를 대신하지 않습니다.
- 승인을 묻지 않고, Plan 모드에서도 씁니다. NexaCoder 자신의 폴더에만 쓰기 때문입니다.
- `.nexacoder`는 git에 올라가지 않으므로 이 PC에서만 쓰는 메모입니다. 팀과 나눌 내용은 `AGENTS.md`(`/remember`)에 적으세요.
- `/memory`가 메모를 보여주고, `/memory clear`가 지웁니다. 파일을 직접 고쳐도 됩니다. `/status`에 메모 수가 나옵니다.
- 끄려면 설정에 `"agent": { "memory": false }`를 넣습니다. 도구가 없어지고 파일도 읽지 않습니다. `nexacoder eval`은 과제마다 같은 조건에서 시작하도록 늘 끕니다.

### 작업 레시피
흔한 작업의 절차를 4줄 안팎으로 요청 바로 앞에 붙입니다. 내장 레시피(`bug`, `feature`, `rename`, `refactor`, `tests`, `build`, `architecture`, `ui`)는 작은 모델 프로필에서 켜지고, `agent.recipes`를 `"on"`이나 `"off"`로 바꿀 수 있습니다. 저장소의 레시피는 `"off"`가 아니면 모델과 상관없이 쓰입니다. UI 디자인과 아키텍처 개선처럼 작업이 명확할 때만 해당 레시피를 고릅니다. 버그 수정은 넓은 디자인 변경보다 우선하며, 설명만 요청한 경우에는 수정 레시피를 적용하지 않습니다.

`AGENTS.md`에 적기: 괄호 안의 낱말이 요청에 있으면 그 레시피가 붙습니다. 이름이 내장 레시피와 같으면 내장 것을 대신합니다.
```markdown
## Recipe: 화면 추가 (새 화면, 새 창, window)
1. Views/OrderView.xaml과 그 ViewModel을 먼저 읽는다.
2. ViewModel은 ViewModels 폴더에 만들고 ViewLocator에 등록한다.
3. build로 확인한다.
```
위키에 적기: `tags: recipe, 새 화면, 새 창`처럼 `recipe` 태그를 단 페이지가 레시피가 되고, 나머지 태그가 낱말입니다. `AGENTS.md`는 늘 시스템 프롬프트에 들어가지만 위키 페이지는 맞는 요청에만 붙으므로, 레시피가 여럿이면 위키가 낫습니다. 레시피는 1500자까지, 요청마다 하나만 붙습니다.

검증 우선 개발 레시피와 선택형 UI 레시피, 외부 스킬 도입·평가 기준은 [스킬 도입 검토](docs/skill-adoption.md)를 참조하세요.
### 개발 스킬
C#, WPF, 윈폼 코드를 짤 때 자주 틀리는 점을 모은 짧은 안내입니다. NexaCoder에 들어 있고 설정 없이 쓰입니다. 수정 요청에만 붙습니다.

| 스킬 | 주제 |
|---|---|
| `csharp` | 스레드, async와 취소, 숫자·날짜와 언어 설정, 파일과 CSV, 중간에 실패할 수 있는 변경, LINQ, 인터페이스, .NET Framework 4.x의 새 파일, 테스트, 이벤트와 해제 |
| `wpf` | 배치, 스타일과 리소스, 변경 알림, 명령과 버튼, 트리거, 입력 검사, 찾기, 새 창과 UserControl, UI 스레드 |
| `winforms` | 디자이너 파일, 앵커와 도킹, 다른 스레드에서 온 이벤트, DataGridView, 새 폼 |

- 고르는 것은 모델이 아니라 NexaCoder입니다. 요청에 "WPF"나 `MainWindow.xaml`이 있으면 `wpf`를 붙입니다. `MainForm`처럼 이름만 있으면 저장소에 `MainForm.Designer.cs`와 `MainForm.xaml` 중 어느 것이 있는지 봅니다. 주제의 낱말("스레드", "CSV")이 있으면 그 주제를 붙입니다. 요청에 없어도 모델이 `.xaml`이나 `.Designer.cs` 파일을 열면 그 파일 아래에 붙습니다. 같은 내용을 한 대화에서 두 번 붙이지 않습니다.
- 컨텍스트가 16,384토큰보다 작으면 요청에 맞는 주제만 1500자까지, 그보다 크면 스킬 전체를 6000자까지 붙입니다. 붙은 스킬은 화면에 `Skills: wpf (Layout)`처럼 나옵니다.
- 붙은 것으로 모자라면 모델이 `skill` 도구로 엽니다. 도구 설명에는 스킬 이름과 한 줄 설명만 있고, 본문은 `name`, 주제나 딸린 파일은 `part`, 긴 글의 나머지는 `offset`으로 부를 때만 읽습니다. 16,384토큰보다 작은 컨텍스트에서는 직접 만든 스킬이 있을 때만 이 도구를 보냅니다.
- `agent.skills`: `"on"`(기본), `"off"`, 또는 쓸 이름(`"wpf, csharp"`). `/skills`가 있는 스킬과 그 파일 위치를 보여 줍니다.

직접 만들기: 저장소의 `.agents/skills/<이름>/SKILL.md`(git에 올려 팀과 나눔), `.nexacoder/skills/<이름>/SKILL.md`(이 PC에서만), 또는 모든 저장소에 쓸 `~/.nexacoder/skills/<이름>/SKILL.md`에 적습니다. 이름이 기본 스킬과 같으면 그것을 대신합니다.
```markdown
---
name: plc
description: PLC 통신 코드
words: PLC, 설비 통신
files: Plc*.cs
---
- 주소는 PlcMap.cs에만 적는다.

## 재연결 (재연결, 끊김, timeout)
- 다시 연결하기 전에 읽던 값을 버린다.
```
`words`는 요청에서 찾을 낱말, `files`는 그 종류의 파일, `projects`는 csproj에 있어야 하는 글자입니다. `needs`에는 폴더에 있어야 하는 파일(`*.cs`처럼 `*`를 넣어)과 요청의 낱말을 적습니다. 둘 중 하나도 없으면 붙지 않습니다(빈 폴더에는 붙음). `csharp`가 이것을 써서, C# 코드가 없는 폴더에서는 요청이 C#을 말할 때만 붙습니다. 첫 제목 앞의 글은 늘 붙고, 제목 아래의 글은 괄호 안의 낱말이 요청에 있을 때 붙습니다. 자리가 모자라면 낱말이 많이 맞는 제목부터, 같으면 파일에서 앞에 있는 제목부터 붙습니다. 낱말은 요청에 있는 단어의 첫머리와 비교하고(`표를`은 "목표를"에 맞지 않음), 영어는 단어 전체가 같아야 합니다. 다른 에이전트용 스킬처럼 `name`과 `description`만 있으면 요청을 설명과 비교합니다. 이름의 낱말이 하나 있거나 설명의 낱말이 둘 이상 있으면 붙습니다("추가", "파일", "use"처럼 어디에나 있는 말은 세지 않음). 한국어 요청과 영어 설명처럼 겹치는 낱말이 없으면, 작은 컨텍스트에서는 어느 스킬이 맞는지 모델에게 짧게 한 번 묻습니다(`agent.askForSkills: false`로 끔). 큰 컨텍스트에서는 모델이 `skill` 도구의 설명을 보고 스스로 엽니다. 본문이 길어 다 붙지 않으면 앞부분과 함께 나머지를 여는 방법이 적힙니다. `references/naming.md`처럼 같은 폴더에 둔 파일도 이름만 알려 주고 부를 때 읽습니다.

### 비슷한 성공 사례 (선택)
`"agent": { "similarExample": true }`로 켜면, 수정 요청을 받을 때 이 저장소의 저장된 세션에서 같은 종류이고 낱말이 비슷한 요청을 하나 찾아 그때의 도구 호출 순서를 12단계까지 요청 앞에 붙입니다. 마지막 수정 뒤에 빌드·테스트·목표 조건 중 하나가 통과했고 되돌리지 않은 요청만 씁니다. 코드와 답은 넣지 않습니다. 비슷한 것이 없으면 아무것도 붙이지 않습니다.

효과를 재려면 먼저 eval을 한 번 돌리고, `evals/results/trajectories`를 다른 폴더로 복사한 뒤 `nexacoder eval --examples <그 폴더>`의 보고서를 처음 것과 `--compare`로 비교하세요. 답을 미리 보여 주지 않도록 똑같은 작업의 기록은 쓰지 않습니다.

## 자동 빌드와 테스트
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
- 빌드가 통과해도 창을 여는 순간 예외가 나는 코드가 있습니다. 그래서 작은 모델에서는 빌드가 통과한 뒤 고친 코드를 쓰는 테스트도 이어서 실행하고, 실패하면 빌드 오류처럼 에이전트에게 돌려줍니다(`build.relatedTests`, 기본 `"auto"`). 에이전트가 마지막 수정 뒤에 테스트를 직접 돌렸거나 그 코드를 쓰는 테스트가 없으면 실행하지 않습니다. `"on"`이면 모든 모델에서 실행하고, `"off"`면 빌드만 합니다.

**버그 수정의 확인** (작은 모델 프로필):
- 실패하던 테스트가 사라지거나, 이름이 바뀌거나, 건너뛰게 되면 고친 것으로 보지 않습니다. 통과하던 테스트가 새로 실패해도 마찬가지입니다. 새로 쓴 테스트가 실제로 실행됐는지도 테스트 결과 파일로 확인합니다.
- 실패한 테스트의 파일은 고치지 못합니다. 요청이 테스트를 고치라는 것이거나 그 파일에 컴파일 오류가 있으면 고칠 수 있습니다.
- 원래부터 실패하던 테스트는 한 번 알리기만 하고, 확인할 수 없는 것(직접 정한 테스트 명령 등)은 막지 않습니다.

**고칠 파일을 정한 요청**: `OrderService.cs만 수정해 줘`, `only change A.cs and B.cs`처럼 쓰면 그 파일만 고칩니다.
- 다른 파일을 고치려는 도구와 명령 실행은 거절하고 모델에게 이유를 알립니다. 읽기, 빌드, 테스트는 그대로 됩니다.
- 아직 없는 파일도 적을 수 있고, 같은 이름의 파일이 여럿이면 모두 고칠 수 있습니다.

**빌드가 읽지 않는 파일의 확인** (`build.checks`):
- 워크플로우(`.workflow`)나 YAML처럼 빌드가 읽지 않는 파일은 빌드로 확인되지 않습니다. 그런 파일을 검사하는 명령을 `build.checks`에 적으면, 에이전트가 그 파일을 고친 턴이 끝날 때 NexaCoder가 실행합니다. 종료 코드가 0이 아니면 출력을 빌드 오류처럼 에이전트에게 돌려줘 같은 턴에서 고치게 합니다(`build.maxFixAttempts`까지).
  ```jsonc
  "build": {
    "checks": [
      { "name": "emulator", "files": ["*.workflow", "emulator*.yaml"], "command": "C:\\NexaEmulator\\NexaEmulator.Console.exe emulator.yaml --check --strict" }
    ]
  }
  ```
- `files`는 저장소 루트 기준 glob입니다. `/`가 없으면 어느 폴더에서든 파일 이름과 맞춥니다(`*.workflow`). 맞는 파일이 그 검사가 마지막으로 돈 뒤에 바뀌었을 때만 실행합니다. 빌드와 같이 실패하면 한 번에 돌려줍니다.
- 명령은 cmd.exe로 저장소 루트에서 실행합니다. 제한 시간은 `timeoutSeconds`(기본 `build.commandTimeoutSeconds`)입니다. `build.buildCommand`처럼 `build` 권한으로 실행합니다(기본 확인).
- 프로그램을 찾지 못하거나 권한 규칙이 막으면 한 번 알리고 그 세션에서는 그 검사를 끕니다. 프로그램은 전체 경로나 `.\tools\...`처럼 루트 기준 경로로 적는 것이 확실합니다.
- 에이전트에게도 어떤 파일을 고치면 어떤 명령이 도는지 알려 줍니다. `build.verify`가 `"off"`면 이 검사도 꺼집니다.
- NexaEmulator 워크플로우라면 `--check --strict`(형식·포트·연결 오류, MAP에 없는 태그)를 두고, 기대 시험까지 보려면 `NexaEmulator.Console.exe emulator.yaml --expect emulator.expect.yaml --free-ports`를 두 번째 검사로 둡니다(`timeoutSeconds`는 기대 파일의 timeout보다 길게). `--free-ports`(NexaEmulator 0.3.2부터)는 빈 포트에 따로 띄우므로, 같은 설정을 화면이나 서비스로 띄워 둔 채로도 돕니다. 없으면 그때 종료 코드 6으로 실패합니다. 설비 폴더에서 `NexaEmulator.Console.exe emulator.yaml --init-agent`를 부르면 이 검사들(기대 시험 검사는 0.3.3부터)과 MCP 서버를 적은 `nexacoder.json`, 그리고 `AGENTS.md`를 만들어 줍니다.

**프로그램 실행**: "만들고 실행해줘"라고 하면 에이전트가 빌드한 뒤 `run_command`로 실행하고 출력을 보여줍니다. NexaCoder는 이 PC에 무엇으로 빌드할 수 있는지(.NET SDK, Visual Studio의 MSBuild)를 모델에게 알려줍니다. .NET SDK 없이 Visual Studio만 있으면 `dotnet new`/`dotnet run` 대신 옛 형식 csproj(.NET Framework)를 만들어 MSBuild로 빌드하고 `bin\*.exe`를 실행하게 합니다. 입력을 받는 프로그램은 입력 파일로 실행하고(`app.exe < input.txt`), 창을 띄우는 프로그램은 실행하지 않고 이유를 알려줍니다.

## 권한
- 기본값: 일반 읽기는 허용하고, 수정(`edit`), 빌드(`build`), 테스트(`test`), 명령(`command`), MCP 도구(`mcp`), 웹 조회(`web`, [웹 조회](#웹-조회-선택)), 다른 프로그램의 창 읽기(`screen`)와 조작(`screen_act`), 저장소 밖 폴더의 파일 수정과 명령 실행(`external_directory`)은 확인합니다. 처음 실행할 때 `autoApprove`는 `false`입니다.
- 저장소 밖 폴더의 파일은 묻지 않고 읽습니다(`external_read`). 다른 프로젝트를 읽고, 찾고, 비교할 때 승인이 필요 없습니다. 수정은 그대로 묻습니다.
  - 비밀번호나 로그인 정보가 있는 곳은 읽을 때도 묻습니다. `.ssh`, `.aws`, `.azure`, `.config`, `.nexacoder` 같은 폴더, `AppData`의 프로그램 데이터, `nexacoder.json`(API 키), `id_rsa`, `.git-credentials` 등입니다. 검색에서는 빼고, 뺐다고 알려 줍니다.
  - 밖의 파일을 읽을 때마다 확인하려면 `"external_read": "ask"`, 아예 막으려면 `"external_directory": "deny"`로 두세요. `external_directory`에 폴더별 규칙을 적었다면 읽기에도 그 규칙이 적용됩니다.
  - 이 버전 전에 만든 설정 파일에 `"external_directory": "ask"`가 있어도 읽기는 묻지 않습니다.
- 기본값은 `defaultPermissions`로 바꿉니다. 값은 `allow`(묻지 않음), `ask`(매번 확인), `deny`(차단)입니다. 예를 들어 수정은 묻지 않고 명령만 확인받으려면:
  ```json
  "defaultPermissions": { "edit": "allow", "command": "ask" }
  ```
- 대화 중에는 `/permissions`가 현재 기본값과 규칙을 보여줍니다. `/permissions edit allow`처럼 바꿀 수 있고, `/permissions auto on`은 `-y`와 같습니다. 이렇게 바꾼 기본값은 종료하면 사라지니, 계속 쓰려면 설정 파일에 넣으세요.
- 사용자 기본값 또는 일치하는 규칙에 `deny`가 있으면 이후 `allow`보다 우선합니다. `.env`와 키 파일 읽기·수정은 매번 별도 확인하며 `.git` 수정은 차단합니다.
- 저장소의 `nexacoder.json`은 함께 받은 파일이라 권한을 좁힐 수만 있습니다. `autoApprove`, `defaultPermissions`의 `allow`와 저장소의 모든 허용 규칙은 무시하고 경고를 보여줍니다. 저장소의 `ask`는 사용자 자동 승인·기존 허용보다 우선해 매번 확인하며 `deny`는 차단합니다. 권한을 넓히는 설정은 `nexacoder.exe` 옆의 `nexacoder.json`이나 `~/.nexacoder/config.json`에 두세요. API 키(`llm.apiKey`)도 저장소 파일에서는 무시합니다([API 키](#설정-파일)).
- `run_command`는 기본으로 매번 승인을 받습니다. "always"는 그 명령줄에만 적용됩니다.
- **"always"로 답한 승인은 저장됩니다.** 같은 프로젝트에서는 새 세션을 열거나 프로그램을 다시 켜도 묻지 않습니다. 다른 프로젝트에는 적용되지 않습니다.
  - 명령은 그 명령줄과 실행 폴더, MCP는 그 도구, 웹은 그 사이트, 빌드와 테스트는 그 대상에만 적용됩니다. 수정(`edit`)은 그 프로젝트의 모든 수정에 적용됩니다.
  - `/permissions`가 저장된 목록을 보여 줍니다. 창에서는 `Delete` 버튼으로, 콘솔에서는 `/permissions forget 2`나 `/permissions forget all`로 지웁니다. 지우면 다시 묻습니다. 창의 사이드바에는 "3 always allowed"처럼 개수가 나옵니다.
  - 매번 묻는 것(`.env`와 키 파일, 로그인 정보가 있는 폴더, 명령을 잇거나 리디렉션하는 명령, 저장소의 `ask` 규칙, 웹 내용을 읽은 뒤의 명령)에는 "always" 버튼이 없습니다. 비밀번호나 토큰이 들어 있는 명령은 이번 세션에만 적용하고 파일에 쓰지 않습니다.
  - 저장 위치는 `~/.nexacoder/approvals.json`입니다. 저장소 안에 두지 않으므로, 받은 저장소가 스스로 권한을 넓힐 수 없습니다. `deny` 규칙은 저장된 승인보다 우선합니다.
- 규칙으로 허용할 수 있습니다: `{ "action": "command", "path": "git status*", "effect": "allow" }`. `*`는 아무 글자와 맞습니다.
- `&`, `|`, `>`, `<`, `^`, `%` 등이 들어간 명령(연결, 파이프, 리디렉션, 변수)은 허용 규칙이 있어도 승인을 받습니다.
- `-y`(`autoApprove`)는 일반 읽기·수정·빌드·테스트만 자동 승인합니다. 명령·MCP·웹·외부 폴더 수정·민감 파일은 별도 승인 정책을 적용합니다. 승인된 프로세스 자체는 현재 OS 사용자 권한으로 실행됩니다. 이 정책은 OS 샌드박스가 아니며 빌드·테스트도 저장소 코드를 실행할 수 있으므로 신뢰한 저장소에서만 자동 승인하세요. 감사 기록은 메모리 내 제한된 기록이며 영구 보안 로그나 모든 세션 출력의 비밀정보 삭제를 보장하지 않습니다.

## 회사 정책 파일 (선택)
관리자가 이 PC에서 쓸 수 있는 서버와 폴더를 정하는 파일입니다. 사용자 설정, 저장소 설정, 환경 변수, `-y`, "always" 답으로는 이 제한을 풀 수 없습니다. 파일이 없으면 아무것도 제한하지 않습니다.

```json
{
  "name": "3라인",
  "llmServers": [ "10.20.0.5:8000", "*.llm.corp" ],
  "mcpServers": [ "http://10.20.0.9:3000", "C:/Tools/NexaEmulator/NexaEmulator.Console.exe *" ],
  "webHosts": [],
  "folders": [ "D:/Work", "C:/Users/*/source" ],
  "readOnlyFolders": [ "//fileserver/specs" ],
  "permissions": [
    { "action": "command", "effect": "ask" },
    { "action": "command", "path": "git push*", "effect": "deny" }
  ],
  "allowAutoApprove": false
}
```

| 항목 | 뜻 |
|---|---|
| `llmServers` | 코드를 보내도 되는 모델 서버. 두 번째 모델(`llm.escalation`, `llm.visionModel`, 서브에이전트)과 `llm.proxy`에 적은 프록시도 여기에 있어야 합니다 |
| `mcpServers` | MCP 서버의 주소(`http://...`), 또는 프로그램의 전체 경로와 인수. 끝에 ` *`를 붙이면 인수는 아무것이나 됩니다 |
| `webHosts` | `web_fetch`와 웹 검색이 연결해도 되는 주소. `[]`이면 웹 도구를 끕니다 |
| `folders` | 열 수 있는 폴더이자, 파일을 읽고 고칠 수 있는 폴더(그 아래 모두 포함). `*`는 폴더 이름 하나입니다 |
| `readOnlyFolders` | 읽기만 하는 폴더. `folders` 안의 폴더도 적을 수 있습니다 |
| `permissions` | 사용자 설정보다 엄격한 권한. `ask`는 매번 묻고(always 버튼 없음), `deny`는 막습니다. `allow`는 쓸 수 없습니다 |
| `allowAutoApprove` | `false`이면 `-y`와 자동 승인을 쓸 수 없습니다 |

- 적지 않은 항목은 제한하지 않습니다. 빈 목록(`[]`)은 하나도 허용하지 않는다는 뜻입니다.
- **서버를 적는 법**: `10.20.0.5`(모든 포트), `10.20.0.5:8000`, `10.20.*`, `*.corp`, `https://llm.corp`. `/v1` 같은 경로는 적지 않습니다.
- **두는 곳**: `C:\ProgramData\NexaCoder\policy.json`. 관리자만 쓸 수 있는 폴더로 만드세요. `nexacoder.exe` 옆의 `nexacoder.policy.json`도 읽습니다. 다만 사용자가 그 폴더를 고칠 수 있으면 지울 수도 있습니다. 둘 다 있으면 둘 다 지켜야 합니다. `.yaml`과 `.yml`도 됩니다.
- **확인하기**: `nexacoder policy`가 지금 적용 중인 정책을 보여 줍니다. `nexacoder policy 새파일.json`은 배포하기 전에 파일이 맞는지 검사합니다. `/status`에도 정책 파일이 나옵니다.
- 파일에 틀린 곳이 있으면(모르는 항목 이름 포함) NexaCoder는 이유를 알려 주고 시작하지 않습니다. 오타 때문에 제한이 빠지는 일을 막기 위해서입니다.
- 정책은 프로그램을 켤 때 한 번 읽습니다. 고친 정책은 다시 켜면 적용됩니다.
- **막지 못하는 것**: 승인된 명령, 빌드, 테스트, MCP 프로그램은 사용자의 Windows 권한으로 실행되므로, 그 안에서 다른 폴더를 읽거나 다른 서버에 연결하는 것은 이 파일로 막지 못합니다. 필요하면 `permissions`에서 `command`를 `deny`로 두고, 방화벽과 폴더 권한을 함께 쓰세요.

## 웹 조회 (선택)
인터넷이 되는 PC에서 에이전트가 문서, API 레퍼런스, 오류 메시지를 찾아보게 할 수 있습니다. 기본은 꺼져 있고, 폐쇄망에서는 그대로 두면 됩니다.

- 켜기: 데스크톱 앱 오른쪽 사이드바의 "Web lookups" 스위치나 `/web on`(콘솔도 같음). 이번 실행에만 적용되고, 계속 쓰려면 설정 파일에 `"web": { "enabled": true }`를 넣습니다.
- 도구:
  - `web_fetch`: 페이지를 받아 마크다운 비슷한 글자로 바꿉니다. 스크립트, 메뉴, 숨긴 글은 빼고, 긴 페이지는 `web.maxChars`(기본 16,000자)씩 나눠서 `start_index`로 이어 읽습니다. GitHub 파일 페이지는 원본(raw) 파일로, `http`는 `https`로 바꿔 받습니다. 받은 페이지는 15분 동안 다시 받지 않습니다.
  - `web_search`: `web.search`를 설정해야 생깁니다. Google(데스크톱 앱의 Edge, 키 없음), SearXNG(사내에 띄운 것, `settings.yml`의 `search.formats`에 `json` 필요), Google(Serper.dev), Brave Search API, Tavily, Gemini(Google 검색 그라운딩)를 쓸 수 있습니다. Bing API는 종료되어 지원하지 않습니다.
  ```json
  "web": {
    "enabled": true,
    "allowDomains": ["learn.microsoft.com", "*.nuget.org"],
    "search": { "provider": "searxng", "url": "http://searx.corp:8080" }
  }
  ```
  - Google(`"provider": "google"`, 데스크톱 앱 전용): 키도 외부 LLM도 쓰지 않고, Windows에 들어 있는 Edge(WebView2)로 google.com 결과 페이지를 열어 링크, 설명 글, 답변 상자를 읽습니다. Google은 JavaScript를 실행하는 브라우저에만 결과를 주므로 콘솔(`nexacoder.exe`)에서는 쓸 수 없습니다. Google이 "로봇이 아닙니다" 확인을 요구하면 브라우저 창이 화면에 나타나니 직접 답하면 검색이 이어집니다(3분 안에). 쿠키는 `%LOCALAPPDATA%\NexaCoder\WebView2`에 남아 자주 묻지 않습니다. 프록시는 Windows 설정을 따릅니다. 자동 검색을 너무 자주 하면 Google이 더 자주 확인을 요구할 수 있습니다.
  ```json
  "web": { "enabled": true, "search": { "provider": "google", "language": "ko" } }
  ```
  - Google(`"provider": "serper"`): [Serper.dev](https://serper.dev)를 거쳐 실제 Google 검색 결과(링크, 요약 문구, 답변 상자)를 받습니다. Google 자체 검색 API(Custom Search JSON API)는 새 고객을 받지 않고 2027-01-01에 종료되며, google.com 페이지는 JavaScript 없이는 결과를 주지 않아서 이 방법을 씁니다. serper.dev에서 키를 받아 환경 변수에 넣고 `${SERPER_API_KEY}`로 적으세요. `language`(예: `"ko"`)로 결과 언어를 정할 수 있습니다.
  ```json
  "web": { "enabled": true, "search": { "provider": "serper", "apiKey": "${SERPER_API_KEY}", "language": "ko" } }
  ```
  - Gemini(`"provider": "gemini"`): Gemini API의 Google 검색 그라운딩을 씁니다. Gemini가 검색 결과로 쓴 짧은 요약과 출처 목록을 돌려주고, 출처는 Google의 중계 주소가 아니라 실제 페이지 주소로 바꿔 줍니다. LLM을 Google AI(`generativelanguage.googleapis.com`)로 쓰고 있으면 키를 따로 적지 않아도 같은 키를 씁니다. 모델은 `web.search.model`(기본 `gemini-flash-latest`)로 바꿉니다. 검색어가 Google로 나가므로 검색마다 승인을 받습니다.
  ```json
  "web": { "enabled": true, "search": { "provider": "gemini" } }
  ```
- 안전장치:
  - 페이지를 받을 때마다 승인을 받습니다(호스트 단위로 "Always" 가능). 자동 승인(`-y`, `/auto on`)도 웹은 건너뛰지 않습니다. `allowDomains`의 호스트는 묻지 않고, `denyDomains`는 차단합니다. 규칙으로도 정할 수 있습니다: `{ "action": "web", "path": "*.microsoft.com", "effect": "allow" }`(검색은 `path`가 `search`).
  - 웹에서 읽은 글은 `<untrusted_web_content>`로 감싸서 모델에 "지시가 아니라 자료"임을 알립니다. 웹 내용을 읽은 뒤에는 `run_command`와 MCP 도구가 허용 규칙이나 자동 승인이 있어도 다시 승인을 받습니다. 페이지에 숨은 지시로 코드를 밖으로 보내는 것을 막기 위해서입니다.
  - URL이 아주 길거나, 사용자 이름이나 IP 주소가 들어 있거나, 긴 코드 같은 값을 담고 있으면 허용된 호스트라도 전체 URL을 보여주고 묻습니다.
  - 사내망 주소(10.x, 192.168.x, localhost 등)는 받지 않습니다. 사내 위키처럼 필요한 호스트는 `web.privateHosts`에 적습니다. 다른 호스트로 넘겨주는(redirect) 페이지는 따라가지 않고 모델에게 새 주소를 알려줍니다.
  - 프록시는 기본으로 Windows 설정을 로그인한 계정으로 씁니다(`web.proxy`: `"system"`, `"none"`, `"http://proxy:8080"`).
  - 저장소의 `nexacoder.json`에 있는 `web` 설정과 `web` 허용 규칙은 무시합니다.

## 다른 프로그램의 창 읽기와 조작 (선택)
켜면 에이전트가 PC에 열려 있는 창을 글로 읽고, 버튼을 누르거나 값을 입력합니다. 만들고 있는 프로그램을 띄워 두고 "Main 탭에서 온도를 302로 바꾸고 저장되는지 봐줘"처럼 부탁할 수 있습니다. Windows의 UI Automation으로 하므로 **그림을 못 보는 텍스트 모델도 쓸 수 있고**, 그림을 보는 모델은 창 그림도 받습니다. 기본은 꺼져 있습니다.

- 켜기: `/computer on`(콘솔과 데스크톱 앱 모두). 이번 실행에만 적용되고, 계속 쓰려면 설정 파일에 `"computer": { "enabled": true }`를 넣습니다.
- 도구:
  - `screen_windows`: 열린 창의 번호, 프로그램, 제목
  - `screen_read`: 창 하나의 입력 칸과 값, 버튼, 탭, 목록, 표. 모델이 받는 글은 이렇습니다.
    ```
    tabs: [1] "Main" (open) | [2] "Alarm"
    [4] edit "Temp 1" #txtTemp1 = 301
    [5] button "Start" #btnStart (disabled)
    [14] table #gridLot: 201 rows, 5 columns, screen_table reads them
    ```
    `#` 뒤는 코드에 있는 컨트롤 이름이라, 화면에서 본 것을 코드에서 바로 찾습니다. 창이 크면 컨텍스트에 맞게 줄이고, 묶음 번호로 나눠 읽습니다.
  - `screen_table`: 표, 목록, 트리의 행. 스크롤해야 보이는 행도 읽습니다.
  - `screen_look`: 프로그램이 직접 그린 화면(챔버 그림, 차트)까지 봅니다. 모델에 따라 받는 것이 다릅니다.
    | 모델 | 받는 것 |
    |---|---|
    | 텍스트 모델 | 그린 영역의 글자. Windows에 들어 있는 글자 인식으로 읽어서 인터넷이 필요 없습니다 |
    | 그림을 보는 모델(`llm.vision`) | 위의 글자와 창 그림. 컨트롤마다 번호가 그려져 있습니다 |
    | 텍스트 모델 + `llm.visionModel` | 위의 글자와, 그 모델이 그림을 보고 쓴 설명 |

    글자 인식은 작은 글자에서 자주 틀립니다. 크기를 바꿔 두 번 읽어 다르게 나온 글에는 `(unsure)`를 붙입니다. 값이 중요하면 입력 칸이나 표처럼 `screen_read`로 읽히는 곳에서 확인하세요.
  - `screen_act`: 누르기, 입력, 고르기. 한 줄에 한 동작씩 최대 8개를 차례로 하고, 하나가 안 되면 거기서 멈춥니다. 결과로는 창에서 달라진 줄만 돌려줍니다.
    ```
    type 4 = 302
    choose 9 = RCP-B
    press "Save"
    ```
    누르기 직전에 번호의 컨트롤이 아직 같은 것인지 다시 확인합니다. 이름으로 적은 컨트롤은 나타날 때까지 5초 기다립니다. 직접 그린 글자도 번호로 누르고, 그림을 본 모델은 번호가 없는 곳을 `press 42%, 61%`처럼 그림 안의 위치로 누릅니다.
- 요청에 창이라는 말과 함께 열려 있는 창의 제목이나 프로그램 이름이 나오면("Oven Demo 창에서 온도를 305로 바꿔 줘"), 그 창이 열려 있다고 모델에 알립니다. 그 프로그램의 코드가 저장소에 있어도 코드가 아니라 창에서 일합니다. 다른 창의 제목은 보내지 않습니다.
- 마우스 포인터를 움직이지 않아서, 그동안 다른 창에서 계속 일할 수 있습니다. 다만 WPF의 입력 칸은 키보드 포커스가 필요해서 그 창이 1초쯤 앞에 나왔다가 돌아갑니다. 사용자가 키를 치고 있으면 멈출 때까지 기다립니다.
- 안전장치:
  - 프로그램마다 승인을 받습니다("Always"는 그 프로그램에만 적용). 읽기(`screen`)와 조작(`screen_act`)은 따로 묻습니다. 자동 승인(`-y`, `/auto on`)도 건너뛰지 않습니다. 규칙으로도 정합니다: `{ "action": "screen", "path": "EqpControl.exe", "effect": "allow" }`. `screen`이 `deny`인 프로그램은 창 목록에도 나오지 않습니다.
  - 조작을 승인할 때는 할 동작이 한 줄씩 보입니다. 다음은 규칙이나 "Always"가 있어도 **매번** 묻습니다.
    - 되돌릴 수 없거나 장비를 움직일 수 있는 버튼: Start, Stop, Reset, Delete, Send, Home, Vent, Yes, 시작, 정지, 삭제, 원점, 확인 등
    - 연 폴더 밖의 프로그램에서 하는 모든 동작
    - 직접 그린 글자나 그림 안의 위치를 누르는 것(무엇이 눌리는지 미리 알 수 없습니다)
  - 사용자가 그 창에서 마우스나 키보드를 쓰면 남은 동작을 하지 않습니다. 요청을 취소해도 바로 멈춥니다.
  - 명령 창, 레지스트리 편집기, Windows 설정, 비밀번호 관리 프로그램, 다른 AI 에이전트의 창은 조작하지 않습니다.
  - 비밀번호 칸은 읽거나 채우지 않고, 그림에서도 가립니다. NexaCoder 자신의 창도 목록에서 뺍니다.
  - 창 그림은 대화에 가장 새것만 남기고, 저장된 세션 파일에는 넣지 않습니다. `llm.visionModel`이 다른 서버면 그림을 보낼 때마다 묻습니다.
  - 연 폴더 밖의 프로그램에서 읽은 글은 `<untrusted_window_content>`로 감싸고, 그 뒤에는 명령과 MCP 도구가 다시 승인을 받습니다. 메일이나 웹 페이지처럼 남이 쓴 글일 수 있기 때문입니다.
  - 창은 별도 프로그램(`nexacoder-screen.exe`)이 읽습니다. 응답하지 않는 창이 있으면 그 프로그램만 끝내고 다시 시작합니다. 한 창을 읽는 시간은 `computer.timeoutSeconds`(기본 20초)까지입니다. PC나 프로그램이 바빠서 다 읽지 못하면 그렇게 알려 주고, 컨트롤이 없어졌다고 하지 않습니다.
  - 저장소의 `nexacoder.json`에 있는 `computer` 설정은 무시합니다.
- 못 하는 것: WPF 프로그램이 직접 그린 곳은 읽기만 되고 누르지 못합니다(진짜 마우스만 받습니다). 최소화한 창은 그림을 찍을 수 없습니다. 관리자 권한으로 실행한 프로그램은 NexaCoder도 관리자로 실행해야 읽힙니다. 끌어서 옮기기, 단축키, 표의 셀 고치기도 아직 못 합니다.

## 프로젝트 위키 (선택)
팀이 코드 구조, 흐름, 디버깅 방법을 마크다운 위키로 정리해 두었다면 작은 모델도 코드를 뒤지기 전에 위키부터 읽게 할 수 있습니다. 읽기만 하고 위키를 고치지는 않습니다.

- 찾기: 저장소 안의 `wiki/`, `docs/wiki/`, `.wiki/`, 그리고 맨 위 폴더 아래의 `wiki/`(예: `.team-wiki/wiki`)나 이름에 wiki가 들어간 폴더 중 `index.md`가 있는 곳을 자동으로 씁니다. 다른 곳이면 `wiki.path`에 적습니다(저장소 기준 상대 경로나 절대 경로, `%USERPROFILE%` 같은 환경 변수 가능). 저장소의 `nexacoder.json`에서는 저장소 안의 상대 경로만 받습니다.
- 프롬프트: 위키가 있다는 것과 `index.md`의 앞부분(`wiki.indexChars`, 기본 3,000자, 앞쪽 front matter는 뺌)을 시스템 프롬프트에 넣고, 코드를 찾기 전에 위키를 보라고 알립니다. 위키와 코드가 다르면 코드를 믿고 그 사실을 말하라고 합니다.
- 도구:
  - `wiki_search`: 페이지 이름, 제목, 태그, 본문에서 낱말을 찾아 점수순으로 보여주고, 페이지마다 가장 잘 맞는 줄 두 개를 붙입니다.
  - `wiki_read`: `index`, `[[페이지명]]`(별칭 `|`, 제목 `#`은 무시), 경로, 제목 중 무엇으로든 페이지를 읽습니다. 긴 페이지는 나눠서 `offset`으로 이어 읽고, 끝에 이 페이지를 링크하는 페이지(`Linked from:`)를 보여줍니다.
- 끄기: `"wiki": { "enabled": false }`. `/status`에 쓰는 위키와 페이지 수가 나옵니다.
```json
"wiki": { "enabled": true, "path": ".team-wiki/wiki", "indexChars": 3000 }
```

## 코드 분석 (호출 흐름)
"OrderService.Place가 어떻게 동작하는지 분석해 줘"처럼 코드를 설명하거나 분석해 달라고 하면, 모델에게 맡기기 전에 NexaCoder가 요청에 나온 코드에서 출발해 연결된 코드를 따라갑니다. 결과는 요청 앞에 메모로 붙습니다. 모델이 이름이 나온 파일 하나만 읽고 나머지를 짐작해서 답하는 일을 줄이려는 기능입니다. `nexacoder flow <이름>`으로 같은 내용을 직접 볼 수 있습니다(모델은 부르지 않습니다).

**따라가는 것**

| 연결 | 예 |
|---|---|
| 호출과 호출한 곳 | `_stock.Reserve(id)`, `Selector.For(kind).Charge()`, `foreach (var g in _gateways) g.Charge()` |
| 인터페이스와 상위 클래스 뒤의 실제 클래스 | `IStock.Reserve` → `SqlStock.Reserve`. `AddSingleton<IStock, SqlStock>()`처럼 등록한 곳이 있으면 어느 클래스인지도 알려 줍니다 |
| 이벤트와 메시지 | `Changed += OnChanged`, `Changed += (s, e) => { Take(e); }`, `Subscribe<OrderPlaced>(Take)`와 `Publish(new OrderPlaced(id))` |
| 이름으로 찾아서 부르는 메서드(리플렉션) | `GetMethod("OnStart")`, `GetMethod(nameof(X.Run))`, `InvokeMember(...)`, `CreateDelegate(...)`, `GetMethod("On" + name)`(앞뒤가 맞는 메서드 모두) |
| 조각으로 만든 이름으로 부르는 메서드 | `Run("NET", Tags.DOOR_OPEN)`이 안에서 `GetMethod(kind + "_" + name)`을 하면 `NET_DOOR_OPEN` |
| 특성으로 찾는 메서드 | `GetCustomAttribute<CommandAttribute>()`와 `[Command("LOAD")]`가 붙은 메서드 |
| 스레드, 타이머, 대리자 | `new Thread(Loop)`, `new Timer(Tick, ...)`, `Task.Run(() => Work())` |
| 화면 | XAML의 `Click="OnSave"`, WinForms `Designer.cs`의 `Click += ...`와 그 메서드. `new MainForm()`에서는 열릴 때 실행되는 `OnLoad`, `Load` 처리기까지 |
| 상태 변경과 설정값 | `Status = OrderStatus.Paid`, `config["Mail:Host"]`의 값이 있는 곳(비밀번호나 키의 값은 보여 주지 않습니다) |

- 어디서 시작된 호출인지도 거꾸로 따라가서 한 줄로 적습니다(`which is reached from ...`). 이벤트를 거치면 그 이벤트를 일으키는 코드까지 이어집니다.
- 어디까지인지 말한 질문("호스트(MES)로 보고가 나갈 때까지", "`OrderService`에서 `Mailer`까지")에는 거기까지 가는 가장 짧은 호출 길을 맨 위에 적습니다. 보내는 메서드(`Send...`, `Report...`)가 그 뒤에 있으면 거기까지 이어집니다.
- 요청에 메서드 이름이 없고 태그나 메시지 이름(`DOOR_OPEN`)만 있어도 그 이름을 처리하는 메서드에서 출발합니다.
- 어느 프로젝트도 컴파일하지 않는 파일(옛 복사본, 백업 폴더)은 따라가지 않고, 뺀 폴더를 알려 줍니다. `find_symbol`, `grep`, `read`의 결과에도 `not compiled: in no project`라고 표시합니다.
- 가까운 코드부터 컨텍스트의 1/5까지(최대 10,000토큰) 코드를 그대로 붙입니다. 컨텍스트가 작으면(예: 8K) 최대 두 배까지 붙입니다. 90줄이 넘는 메서드는 분기와 호출만 추려서 보여 줍니다.
- 그래도 자리가 없는 코드는 나눠 읽습니다. 부분마다 모델에게 짧게 물어 메모를 받고, 그 메모를 요청에 붙입니다. 최대 `agent.codeFlowParts`번(기본 4, 0이면 끔)이고, 그만큼 답이 늦어집니다.
- 미리 읽는 데 6분이 넘게 걸릴 것 같으면 읽은 부분까지만 가지고 답합니다. 부분마다 걸린 시간을 알려 줍니다.
- 컨텍스트가 작아(예: 8K) 이 자료를 붙인 뒤 파일을 더 읽을 자리가 없으면, 모델은 도구 없이 이 자료만으로 바로 답합니다. 파일을 더 읽으면 붙인 자료가 밀려나고, 같은 곳을 다시 읽다가 답 없이 끝나기 때문입니다. 모자란 부분은 답에 적고, 다음에 물어볼 메서드를 알려 줍니다.
- 전체를 묻는 질문("전체 구조를 분석해 줘", "프로그램이 어디서 시작해?")에는 프로젝트 목록(프로그램과 라이브러리, 줄 수, 큰 클래스, 참조 관계)과 `Main`이나 `App.xaml`에서 시작하는 흐름을 붙입니다. 모델이 `.sln`과 `.csproj`를 읽느라 컨텍스트를 쓰지 않아도 됩니다.
- 동시성이나 성능을 묻는 질문("느린 이유가 뭐야?", "동시성 문제가 될 곳을 찾아 줘")에는 코드에서 찾은 사실을 함께 붙입니다. 락과 그 안에서 부르는 코드(다른 락, `Thread.Sleep`, DB 접근까지 이어지는 경로 포함), 아무도 기다리지 않는 `Task.Run`과 `BeginInvoke`, `.Result`와 `.Wait()`, `async void`, 쉬지 않는 `while (true)`, 락 없이 바꾸는 공유 필드가 대상입니다. 문제인지는 모델이 판단합니다.
- 응답이 없을 때를 묻는 질문("설비가 응답하지 않으면 어떻게 돼?", "타임아웃 처리를 설명해 줘")에는 그 코드에서 이어지는 시간 제한을 붙입니다. 타이머와 `WaitOne(...)`이 어디 있는지, 몇 초인지(상수는 계산해서), 시간이 지나면 어느 메서드가 실행되고 무엇을 부르는지 적고 그 메서드의 코드도 보여 줍니다.
- 기다림이 어디서 끝나는지도 잇습니다. 요청이 나가는 길과, 답이 들어와 그 기다림을 끝내는 메서드(와 그것을 부르는 곳)를 적습니다. 둘 사이에는 호출이 없어 호출만 따라가면 끊기는 곳입니다. 알아보는 모양은 이름이나 필드로 보관한 타이머, `WaitOne`과 `Set`, `TaskCompletionSource`와 `TrySetResult`(`_pending[id]`처럼 사전에 담은 것도), `Task.WhenAny(..., Task.Delay(...))`, `WaitAsync(시간)`입니다. 특정 프로그램이나 장비의 이름은 쓰지 않습니다.
- 문제점이나 위험을 묻는 질문("이 클래스의 문제점을 찾아 줘")에는 클래스 전체를 봐야 보이는 사실을 붙입니다. 받은 묶음에서 첫 값만 쓰는 곳(`batch.Items[0]`만 있고 반복이나 개수 확인이 없음), 코드 어디에도 이름이 없어 아무도 부르지 않는 메서드, `catch`에서 `ex.Message`만 남기는 곳입니다. 다른 프로그램이 쓸 수 있는 공개 메서드, 특성(`[...]`)이 붙은 메서드, 실행 중에 이름으로 찾을 수 있는 메서드는 안 부른다고 말하지 않습니다. 판단은 모델이 합니다.
- 프로그램 전체를 묻는 질문에는 프로젝트 파일에 없는 것도 붙입니다. 다른 클래스의 이벤트가 모이는 클래스, 하나만 만들어 두루 쓰는 객체(`Store.Instance`)와 그것을 쓰는 파일 수, 실행 중에 클래스를 고르는 메서드와 고르는 기준, 같은 인터페이스를 구현한 클래스가 하나씩 들어 있는 프로젝트들(드라이버 등), 설정이나 자료를 읽는 파일, 어느 프로젝트도 컴파일하지 않는 폴더, 이름으로 클래스를 만들거나 불러오는 곳입니다. 답에 무엇이 들어가야 하는지도 함께 적어 주고, 그래도 답에서 빠진 것은 NexaCoder가 답 아래에 덧붙입니다.
- 요청에 코드 이름이 없으면("주문 처리 흐름을 분석해 줘") 클래스 목록에서 관련된 것을 모델이 먼저 고르게 합니다.
- 답이 읽지 않은 클래스의 동작을 이야기하면, 답에 나온 메서드의 코드를 함께 보내 한 번 다시 답하게 합니다. 긴 메서드는 앞부분과 답이 말한 줄 근처를 보냅니다. 새 답이 나오지 않으면 먼저 나온 답을 그대로 씁니다. 컨텍스트가 작으면 답 전체를 다시 쓰지 않고 고칠 것과 더할 것만 이어서 답합니다. `Log.Write`처럼 곳곳에서 부르는 도우미는 읽지 않아도 됩니다.
- 답에 나온 이름이 코드 어디에도 없으면 비슷한 이름을, 답에 나온 메서드를 아무도 부르지 않으면 그 사실을 답 아래에 알려 줍니다. 모델에게 다시 묻지 않으므로 답이 늦어지지 않습니다.
- 컴파일하지 않고 코드 모양만 봅니다. 실행할 때 정해지는 이름(설정 파일이나 DB에서 읽은 메서드 이름)은 찾지 못합니다. 형식을 알 수 없어 이름만으로 이은 호출에는 `by its name only`라고 적습니다. 정확한 참조가 필요하면 `find_references`를 쓰세요.
- 큰 저장소의 첫 질문에서는 파일을 읽느라 몇 초 걸립니다(C# 파일 3,200개에서 약 7초). 30초를 넘거나 C# 파일이 5,000개를 넘으면 건너뜁니다.
- 끄려면 `"agent": { "codeFlow": false }`로 둡니다.

## 참조 찾기 (find_references)
에이전트는 멤버 이름을 바꾸거나 시그니처를 고치기 전에 `find_references`로 쓰는 곳을 모두 찾습니다. grep과 달리 컴파일러가 이름을 해석하므로 다음을 구분합니다.
- 오버로드: 선언한 줄로 찾으면 그 오버로드의 호출만, 형식 이름과 함께 찾으면 그 형식의 오버로드 전체
- 이름만 같은 다른 형식의 멤버, 주석과 문자열 안의 같은 단어
- 재정의(`override`)와 인터페이스 구현(명시적 구현 포함). 이들을 거친 호출에는 `through an override`, `through an implementation` 표시가 붙습니다.
- 쓰는 방식: `call`, `new`, `write`, `read/write`, `base type`, `attribute`, `type`, `nameof`, `using`
- 지역 변수와 매개 변수(파일과 줄로 지정), 생성자, 인덱서, 참조한 DLL의 형식과 멤버(`Console.WriteLine`)

**동작 방식**: MSBuild를 실행하지 않고 NexaCoder가 `.csproj`를 직접 읽어 메모리에서 컴파일합니다.
- SDK 형식과 예전 형식 프로젝트를 모두 읽습니다. `Directory.Build.props`, 조건(`Condition`), `Compile Include/Remove`, `ProjectReference`, `DefineConstants`, `LangVersion`, `ImplicitUsings`를 반영합니다.
- 패키지 참조는 복원 결과(`obj/project.assets.json`)에서, 예전 형식의 DLL 참조는 `HintPath`에서 찾습니다. `HintPath`의 DLL이 같은 저장소의 프로젝트가 만드는 것이면 프로젝트 참조로 봅니다. 그래서 빌드하지 않은 저장소에서도 프로젝트 사이의 호출이 나옵니다.
- 공유 프로젝트(`.projitems`)의 파일은 가져다 쓰는 프로젝트의 파일로 읽습니다.
- 실행할 때 만들어지는 이름으로 부르는 곳(`GetMethod(kind + "_" + name)`)은 컴파일러의 참조에 없습니다. 이런 곳은 결과 끝에 `Called by a name that is put together when the program runs`로 따로 보여 줍니다.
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

SVN 작업 복사본은 [C# 기반 SVN MCP](docs/svn-mcp.md)를 사용해 Node.js 없이 연결할 수 있습니다. 기존 svn.exe와 작업 복사본을 지정하고, 읽기 전용으로 사용합니다.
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
- `/mcp start <이름>`, `/mcp stop <이름>`, `/mcp restart <이름>`으로 서버 하나를 켜고 끕니다. 끈 서버는 에이전트가 불러도 다시 켜지지 않습니다.
- 도구가 많은 서버는 `"offer": "onRequest"`로 두면, 요청에 서버나 도구 이름이 나올 때만 도구 설명을 보냅니다. 평소에는 이름만 알려 주고, 모델이 부르면 실행합니다. 기본 `"auto"`는 도구 라우터(`agent.router`)가 켜져 있을 때만 이렇게 하고, `"always"`는 라우터와 상관없이 늘 보냅니다.
- 시간 제한: `timeoutSeconds`(기본 120)는 도구 호출 하나, `startupTimeoutSeconds`(기본 30)는 연결과 도구 목록 받기입니다. `"enabled": false`로 끌 수 있습니다.

**기본 SVN MCP**: SVN 작업 복사본 루트를 열고 신뢰할 수 있는 로컬 SVN 클라이언트를 설치하면 별도 MCP 설정 없이 연결합니다. 필요할 때 실행하고 오프라인 조회 도구만 제공합니다. [SVN 설정과 제한](docs/svn-mcp.md)을 참고하세요.

**기본으로 있는 시뮬레이터 서버**: [NexaEmulator](https://github.com/imagineiluv/NexaOps.Simulator)(PLC)와 NexaSimulator(SECS/GEM)가 이 PC에 있으면 설정하지 않아도 `plc`와 `secs` 서버로 붙습니다.
- 프로그램은 NexaCoder 폴더 옆에서 찾습니다(예: `NexaCoder`와 나란히 있는 `NexaEmulator` 폴더나 그 안의 `dist`). 다른 곳에 있으면 `simulators.folder`에 적으세요. MCP 도구가 없는 옛 버전이면 `/mcp`가 그렇게 알려 줍니다.
- 필요할 때만 켜집니다. 요청에 시뮬레이터 이야기가 나오면 그때 프로그램을 켜고 도구를 모델에게 보냅니다. 관계없는 요청에는 도구 설명을 보내지 않으므로 컨텍스트를 쓰지 않습니다.
  - `에뮬레이터`, `시뮬레이터`, `NexaEmulator`, `emu_check`, `*.scenario.yaml` 같은 말이면 켜집니다.
  - `PLC`, `MAP`, `SECS`, `S6F11`, `*.workflow` 같은 말은 일반 코드 이야기일 수도 있어서, 연 폴더에 시뮬레이터 설정 파일이 있거나 서버가 이미 켜져 있을 때만 셉니다.
  - 연 폴더에 시뮬레이터 설정 파일이 바로 들어 있으면(하위 폴더 말고) 세션과 함께 켜집니다.
- 설정 파일은 연 폴더에서 찾습니다(네 단계 아래까지). 없으면 NexaEmulator 창에서 마지막에 연 파일을, 그것도 없으면 `emulator.yaml`과 `simulator.yaml`을 씁니다. 직접 정하려면 `simulators.plcSettings`와 `simulators.secsSettings`에 적으세요.
- 읽고 검사하는 도구(`emu_tags`, `emu_check`, `sim_messages` 등)는 묻지 않고 쓰고, 장치를 켜거나 값을 쓰는 도구는 물어봅니다. 권한 규칙으로 바꿀 수 있습니다. 컨텍스트가 24,000토큰보다 작으면 파일을 쓰고 검사하는 도구만 보냅니다.
- `mcpServers`에 같은 이름(`plc`, `secs`)이나 같은 프로그램을 적어 두었으면 그 설정을 씁니다. 끄려면 `"simulators": { "enabled": false }`입니다.

**승인**:
- MCP 도구 호출은 인자를 보여주고 승인을 받습니다. `[a]lways`는 그 도구 하나에만 적용됩니다. 규칙으로 허용할 수도 있습니다: `{ "action": "mcp", "path": "docs/*", "effect": "allow" }`. 경로는 `서버/도구`이고, 모든 서버는 `**`입니다.
- 저장소의 `nexacoder.json`에 정의된 서버는 시작하기 전에 확인을 받습니다. 저장소를 받아서 열기만 해도 그 안에 적힌 프로그램이 실행되는 것을 막기 위해서입니다. `[a]lways`로 답하면 `~/.nexacoder/trusted-mcp.json`에 기억하고, 정의(명령, 인자, 환경 변수, URL)가 바뀌면 다시 묻습니다. `nexacoder.exe` 폴더의 `nexacoder.json`, `~/.nexacoder/config.json`, `--config`로 정의한 서버는 묻지 않습니다.
- 계획 모드(`/plan`, `--plan`)에서는 서버가 읽기 전용(`readOnlyHint`)으로 표시한 도구만 씁니다.
- `-y`(`autoApprove`)는 MCP 호출이나 저장소 서버 시작을 자동 승인하지 않습니다. 사용자의 명시적 허용 또는 서버 정의 확인이 필요하며 저장소의 제한과 거부 규칙은 그대로 적용됩니다.

**제한**:
- 도구만 지원합니다. 리소스, 프롬프트, 샘플링, elicitation은 지원하지 않습니다.
- 예전 HTTP+SSE 전송(GET `/sse`로 연결하는 2024-11-05 방식)과 OAuth 로그인은 지원하지 않습니다. 토큰은 `headers`로 넘기세요.
- MCP 도구가 바꾼 파일이나 외부 상태는 `/undo`로 되돌리지 못합니다.

## 목표 모드 (goal)
한 요청으로 끝내지 않고, 정해 둔 조건이 모두 맞을 때까지 요청을 이어 갑니다. 끝났는지는 모델이 아니라 NexaCoder가 조건을 직접 돌려서 정합니다.
```powershell
nexacoder run --goal --check build --check "test OrderTests" "OrderService에 주문 취소를 추가해 줘"
```
대화에서는 `/goal OrderService에 주문 취소를 추가해 줘 --check build --check "test OrderTests"`입니다.

| 조건 | 맞는 때 |
|---|---|
| `build` | 빌드가 됨 |
| `test`, `test <필터>` | 테스트가 하나 이상 돌고 모두 통과. `test related`는 세션에서 바꾼 코드를 쓰는 테스트만(없으면 전부). 빠르지만 다른 테스트가 깨진 것은 못 봅니다 |
| `run <명령>` | 종료 코드가 0 (`run_command`와 같은 권한 확인) |
| `judge` | 모델이 빠진 것이 없다고 판정 (이것만 쓰면 2라운드까지) |
| `file <경로>`, `file <경로> has <정규식>`, `file <경로> lacks <정규식>` | 파일이 있음, 내용에 있음, 내용에 없음 |

- 라운드 하나가 요청 하나입니다. 끝날 때마다 조건을 돌리고, 실패한 내용을 다음 라운드의 요청으로 보냅니다.
- 대화에서 `--check` 없이 `/goal <목표>`만 쓰면 조건(`build`, 필요하면 `test`)을 제안하고 시작할지 묻습니다.
- 목표가 버그 수정이면("합계가 잘못 나와요, 고쳐 줘") 고치기 전에 실패하는 테스트부터 쓰라고 합니다. 테스트 말고 다른 코드를 고치기 전에 그 테스트가 실패하면 버그를 재현한 것으로 보고 목표의 조건에 자동으로 더합니다. 나중에 그 테스트를 지우면 조건이 맞지 않습니다. 재현한 테스트 없이 끝나면 그렇다고 알려 줍니다. `agent.goal.reproduceFirst`를 `false`로 하면 꺼집니다.
- 조건이 모두 맞으면 모델에게 목표에서 빠뜨린 것이 있는지 물어(3번 물어 다수결) 있으면 한 번만 되돌려 보냅니다. `agent.goal.judge`를 `"off"`로 하면 묻지 않고, `"on"`이면 매번 묻습니다. 이런 내부 질문은 서버가 지원하면 JSON 스키마 출력(`response_format`)으로 받습니다.
- 멈추는 때: 조건이 모두 맞음, 한도(`agent.goal`: 5라운드, 150단계, 60분), 파일 변경 없이 같은 실패가 2라운드 이어짐, 모델이 `BLOCKED:`로 사용자 도움을 청함, 조건을 돌릴 수 없음(권한 거절 등), Ctrl+C.
- `/goal`은 라운드별 결과를 보여 주고, `/goal resume`은 새 한도로 이어 갑니다(`nexacoder -c`로 다시 연 세션에서도). `/undo`는 라운드 하나, `/goal undo`는 목표 전체를 되돌립니다. `/goal clear`는 목표만 지웁니다.
- 목표가 끝날 때까지 모델의 할 일 목록이 라운드를 넘어 이어지고, 목표와 마지막 확인 결과가 매 단계 모델에게 한 줄로 보입니다.
- 데스크톱 앱에서도 `/goal`을 씁니다. 도는 동안 입력창 위에 목표, 라운드, 마지막 확인 결과와 멈춤 버튼이 보입니다.
- 권한은 넓어지지 않습니다. 계획 모드에서는 시작하지 않습니다.

**Persistent goal (선택)**: 기존 `/goal` 동작을 유지하면서 누적 한도와 재실행 방지를 사용할 수 있습니다.
- 데스크톱/대화형: `/goal --persistent <목표> --check <검증조건>`
- CLI: `nexacoder run --goal --persistent --check "file done.txt" "작업 목표"`
- 기본값으로 사용할 때는 `"agent": { "goal": { "cumulativeLimits": true } }`로 설정합니다. 명시적인 `--check` 조건, `attempts: 1`, 양수의 `maxRounds`, `maxTotalSteps`, `maxMinutes`(최대 7일)가 필요합니다.
- 최초 목표의 라운드·단계·활동 시간 한도가 재개 시 초기화되지 않습니다. 동일한 검증 실패를 반복하며 파일만 변경하는 경우 제한된 횟수 후 중단합니다. 강제 종료·손상·누락·오래된 체크포인트는 자동으로 재실행하지 않습니다. 작업 파일과 기존 결과를 먼저 검토한 후 새 목표로 진행합니다.
- 세션 단일 쓰기 잠금과 체크포인트 저장 실패 시 실행 거부를 사용합니다. 논리적인 에이전트 단계 한도이며 모든 HTTP 재시도·서브에이전트 호출에 대한 절대 API 호출 한도나 물리적 전원 장애 보장은 아닙니다. Persistent 목표가 남아 있으면 해당 기능을 모르는 구버전으로 세션을 재개하지 마세요.

**여러 번 풀어서 고르기 (선택)**: `agent.goal.attempts`를 2~8로 하거나 `nexacoder run --goal --attempts 3`으로 실행하면, 같은 목표를 저장소 사본에서 각각 따로 풀고 조건을 모두 통과한 것 중 바꾼 줄이 가장 적은 것을 저장소에 적용합니다. 기본은 1(끔)입니다.
```powershell
nexacoder run --goal --attempts 3 --check build --check test "Total 테스트가 실패합니다. 고쳐 주세요."
```
- **토큰은 시도한 횟수만큼 듭니다.** 요청을 묶어 처리하는 서버(vLLM)에서는 시간이 그만큼 늘지 않습니다. 한 번에 하나씩 처리하는 서버(llama.cpp, Ollama 기본 설정)면 `attemptsAtOnce`를 1로 하세요.
- 첫 시도는 설정 그대로, 다음부터는 temperature를 0.15씩 높여(1까지) 서로 다르게 풉니다. 하나가 통과하면 나머지는 그때까지 걸린 시간에 30초를 더한 만큼만 더 기다립니다.
- 기존 테스트에서 줄을 지운 것과 아무것도 바꾸지 않은 것은 다른 통과한 것이 없을 때만 고릅니다. 조건이 느슨하면 엉뚱한 답도 통과하므로, 고치려는 동작을 확인하는 테스트를 조건에 넣으세요. `judge`만 있는 목표는 한 번만 풉니다.
- 통과한 것이 없으면 저장소는 그대로입니다. `/goal resume`은 저장소에서 바로 이어 갑니다.
- 사본에서 고칠 때는 묻지 않고, 적용하기 전에 전체 diff를 보여 주고 한 번 묻습니다(`edit`를 묻게 했을 때). 명령은 평소처럼 묻습니다. 적용한 뒤 저장소에서 조건을 다시 돌리고, `/undo` 한 번으로 되돌립니다. 그사이 사용자가 바꾼 파일이 겹치면 적용하지 않습니다.
- 사본은 임시 폴더(`%TEMP%\nexacoder-attempts`)에 만들고 끝나면 지웁니다. 아직 커밋하지 않은 파일과 `packages`도 복사하고 `.git`과 `obj`는 뺍니다. 저장소가 2GB를 넘거나 디스크가 모자라면 저장소에서 한 번만 풉니다.
- 사본에서는 MCP 도구와 git 기록을 쓸 수 없고, 저장소 밖의 프로젝트를 상대 경로로 참조하면 빌드되지 않습니다.

## 막혔을 때 큰 모델로 (선택)
평소에는 작은 모델로 일하고, 막힌 요청만 큰 모델이 이어받게 할 수 있습니다. `llm`에서 다른 것만 적습니다.
```jsonc
{ "llm": { "model": "qwen3-8b", "escalation": { "model": "qwen3-coder-480b" } } }
```
- 넘어가는 때는 셋입니다: 같은 도구 호출을 반복해서 멈출 때, 자동 빌드 확인이 `build.maxFixAttempts`번 고쳐도 실패할 때, 목표 모드에서 진전 없는 라운드가 `noProgressRounds`번 이어질 때.
- 큰 모델은 같은 대화를 이어받아 그 요청(목표 모드면 그 목표)이 끝날 때까지 일합니다. 다음 요청은 다시 원래 모델이 받습니다. 요청마다 한 번만 넘어갑니다.
- 서버가 다르면 `baseUrl`과 `apiKey`도 적습니다. **대화와 읽은 코드가 그 서버로 갑니다.** 그래서 저장소의 `nexacoder.json`에 적은 것은 무시합니다.
- 효과는 `escalation`을 켜고 끈 eval 보고서로 견줍니다. `escalated` 카운터가 넘어간 횟수입니다.

## 설계와 수정을 나누기 (선택)
수정 요청을 받으면 먼저 한 모델이 코드를 읽고 무엇을 어떻게 고칠지 지시를 쓰고, 원래 모델이 그 지시대로 고칩니다(aider의 architect 방식). 기본은 꺼짐입니다.
```jsonc
{ "agent": { "architect": "escalation" } }   // llm.escalation의 큰 모델이 설계. "same"이면 같은 모델이 따로 생각해서 설계
```
- 설계하는 모델은 읽기와 찾기만 합니다. 쓴 지시는 요청 바로 앞에 들어가고, 원래 모델은 그 자리를 다시 읽고 고칩니다.
- 질문, 이름 바꾸기, `/init`, 목표 모드의 두 번째 라운드부터는 설계를 거치지 않습니다. 설계가 끝나지 않으면 없이 진행합니다.
- 단계 한도는 `agent.subagent.maxSteps.architect`(15), 시간 한도는 `agent.subagent.timeoutSeconds`입니다. `subagent.enabled`는 켜지 않아도 됩니다.
- 요청마다 토큰과 시간이 더 듭니다. 켠 것과 끈 것을 `eval --compare`로 견줘 보고 정하세요. `subagent.architect` 카운터가 설계한 횟수입니다.

## 버그 수정을 정해진 단계로 (선택)
도구를 고르는 데 약한 모델을 위한 방식입니다. C# 버그 수정 요청이면 모델이 다음 행동을 고르지 않고, NexaCoder가 순서대로 진행하면서 단계마다 좁은 질문 하나만 합니다(Agentless 방식). 기본은 꺼짐입니다.
```jsonc
{ "agent": { "pipeline": "bugfix" } }
```
1. **찾기**: 요청이 테스트 얘기면 먼저 테스트를 돌려 실패한 자리를 봅니다. 요청에 가까운 순서로 파일 목록을 주고 볼 파일을 고르게 합니다. 파일이 길면 멤버도 고르게 합니다.
2. **재현**: 가장 가까운 테스트 클래스를 보여 주고, 버그 때문에 실패하는 테스트를 하나 받아 그 클래스에 넣고 돌립니다. 빌드되지 않거나 버그가 있는데도 통과하면 빼고 한 번 더 받습니다. 이미 실패하는 테스트가 있으면 건너뜁니다.
3. **고치기**: 고른 코드만 보여 주고 바꿀 부분을 받아 적용합니다. 모델이 다른 코드를 보여 달라고 하면 세 번까지 더 보여 줍니다. 없는 이름을 대면 그와 가까운 파일의 목록을 보여 줍니다. 고른 코드가 쓰는 형식은 멤버 목록도 함께 보여 줘서, 없는 메서드를 지어내지 않게 합니다. 아무것도 바꾸지 않거나 코드와 맞지 않아 적용할 수 없는 답은 두 번까지 시도로 세지 않습니다.
4. **확인**: 빌드하고 관련 테스트를 돌립니다. 재현한 테스트가 통과해야 고친 것으로 봅니다. 실패하면 **되돌리고** 결과를 알려 준 뒤 원래 코드에서 다시 시도합니다(3번까지). 테스트가 실패했으면 원인이 다른 곳일 수 있으므로, 답에 나온 속성과 필드의 값을 바꾸는 코드를 찾아 함께 보여 줍니다.

- 끝나면 모델은 무엇을 고쳤는지만 답합니다. 대화에는 성공한 읽기, 수정, 확인만 남고, `/undo`로 되돌릴 수 있습니다.
- 못 고치면 바꾼 코드를 모두 되돌리고, 재현한 테스트와 읽은 코드, 실패한 시도를 남긴 채 평소 방식으로 이어 갑니다. 그만큼 토큰과 시간이 더 듭니다.
- 재현 테스트를 만들지 못하면(테스트 프로젝트가 없거나, 요청만으로 맞는 결과를 알 수 없을 때) 없이 고칩니다. 이때는 빌드와 테스트가 통과해도 원인을 맞혔다는 증거가 없으므로, 모델에게 한 번 더 확인하고 재현하지 못했다고 답하게 합니다.
- 요청에 "테스트는 추가하지 마"처럼 적으면 테스트를 쓰지 않습니다.
- 원래부터 실패하던 테스트는 탓하지 않습니다. 바꾸기 전에도 실패했는지 확인하고 답에 적게 합니다.
- `build.verify`가 `"off"`면 빌드와 테스트 없이 고치기까지만 합니다. 질문, 기능 추가, 빌드 오류 수정, 그림이 있는 요청, 목표 모드의 두 번째 라운드부터는 평소 방식입니다.
- 재현 테스트를 스스로 쓰므로, 목표 모드의 `reproduceFirst`는 이 방식을 켜면 쓰지 않습니다.
- 켠 것과 끈 것을 `eval --filter bugfix`로 견줘 보고 정하세요. `pipeline.finished / pipeline.started`가 이 방식만으로 끝난 비율이고, `pipeline.reproduced`는 버그를 테스트로 재현한 횟수입니다. `--attempts`와 함께 쓰면 여러 번 풀어 테스트로 고릅니다.

## 서브에이전트 (선택)
파일을 여러 개 뒤지는 조사나 바꾼 내용의 검토를 다른 에이전트에게 맡깁니다. 서브에이전트는 자기 대화에서 일하고 짧은 보고(`path:line` 포함)만 돌려주므로, 읽은 파일이 원래 대화의 컨텍스트를 채우지 않습니다.

**직접 맡기기**: 설정 없이 바로 됩니다. 데스크톱 앱과 콘솔 대화에서 같습니다.

| 명령 | 하는 일 |
|---|---|
| `/agent <찾을 내용>` | 조사를 맡깁니다. 고치지 않습니다. |
| `/agent review [볼 내용]` | 지금까지 바꾼 내용이 요청대로인지 검토합니다. 요청과 바뀐 내용을 함께 받아 새 대화에서 보고, 필요하면 빌드와 테스트도 합니다. 보고의 첫 줄은 `WRONG`(틀린 곳이 있음)이나 `OK`입니다. |
| `/agent edit <고칠 내용>` | 내용이 분명한 수정 하나를 맡깁니다. |
| `/agent <이름> <할 일>` | 직접 만든 에이전트에게 맡깁니다(아래). `/agent new <이름>`은 새로 만듭니다. |
| `/agent` | 이 세션의 서브에이전트를 봅니다. |
| `/agent 2` | 2번의 대화(콘솔에서는 보고)를 봅니다. |
| `/agent 2 <질문>` | 2번에게 더 묻습니다. 읽은 내용을 기억하고 있어서 처음부터 다시 찾지 않습니다. 앞에서 나오지 않은 이름을 물으면 그 코드만 새로 읽습니다. |

**어디서 할지 고르기**: 서브에이전트가 맡을 만한 일이면 먼저 묻습니다. 대화가 컨텍스트의 1/4을 넘게 차 있는데 여러 파일을 뒤져야 하는 질문이 왔을 때와, 모델이 `subagent` 도구를 부를 때입니다. "서브에이전트"(enter)와 "이 대화"(esc) 중에서 고르고, 한 요청에서는 한 번만 묻습니다. "항상"을 고르면 그 프로젝트에 저장되어 더 묻지 않고, `/permissions`에서 지울 수 있습니다. `"offer": "subagent"`나 `"here"`로 미리 정해 두어도 됩니다. 목표 모드, `nexacoder run`, 파이프로 넣은 입력에서는 묻지 않습니다. 자동 승인일 때는 모델이 맡기는 일을 묻지 않고 실행합니다.

**일하는 모습 보기**: 데스크톱 앱의 사이드바에 서브에이전트마다 상태, 시간, 단계 수, 지금 하는 일이 나오고, 일하는 동안 입력창 위에도 한 줄로 보입니다. 누르면 그 서브에이전트의 대화가 열립니다. 거기서 멈추거나, 끝난 뒤 더 물을 수 있습니다(esc: 돌아가기). 하나를 멈춰도 원래 대화는 이어지고, 그때까지 찾은 내용은 넘어갑니다.

**직접 만든 에이전트**: 자주 시키는 일은 파일로 적어 두고 이름으로 부릅니다. `/agent new map-check`가 채워 넣을 파일을 만들어 에디터로 엽니다(콘솔에서는 경로를 알려 줍니다). 저장하면 바로 `/agent map-check 3번 라인`처럼 쓸 수 있습니다.
```markdown
---
name: map-check
description: 코드의 PLC 주소를 MAP 표와 견줌
kind: explore        # 할 수 있는 일. explore: 찾고 읽기, review: 빌드와 테스트도, edit: 파일 수정도
tools: read, grep    # 이 도구만 씀. 없으면 그 종류의 도구 모두
steps: 20            # 단계 한도(최대 100). 없으면 agent.subagent.maxSteps
---
docs/map.csv의 주소와 코드의 주소를 하나씩 견준다.
표에 없는 주소, 길이가 다른 주소, 두 곳에서 다르게 쓰는 주소를 틀린 것으로 본다.
보고는 표로 한다: 주소, 파일과 줄, 무엇이 다른지.
```
- 파일을 두는 곳: 저장소의 `.agents/agents/`(git에 올려 팀과 나눔), `.nexacoder/agents/`(이 PC에서만, `/agent new`가 만드는 곳), 모든 저장소에 쓸 `~/.nexacoder/agents/`. 이름이 같으면 저장소의 것을 씁니다.
- `kind`가 할 수 있는 것보다 더 하지는 못합니다. `edit`도 파일을 고칠 때는 평소처럼 승인을 받습니다. `description`만 있고 `kind`가 없으면 `explore`입니다.
- 데스크톱 앱은 `/agent`와 빈칸을 치면 이름과 설명을 목록으로 보여 줍니다. 쓸 수 없는 파일이 있으면 프로젝트를 열 때 이유를 알려 줍니다.
- 컨텍스트가 16K보다 작으면 본문의 앞 3,000자까지만 모델에 줍니다. 코드를 읽을 자리를 남기려는 것이고, 잘리면 알려 줍니다.
- 모델이 스스로 부르게 하려면 아래처럼 켭니다. `kinds`에 그 종류나 이름이 있는 것만, 8개까지 알려 줍니다. 14B 이하 모델에는 `explore`로 만든 것만 알려 줍니다.

**모델이 스스로 맡기기**: 기본은 꺼짐입니다.
```jsonc
{ "agent": { "subagent": { "enabled": true } } }
```
- 종류는 `explore`(찾고 읽기)와 `review`(빌드와 테스트도)입니다. 둘 다 파일을 고치지 못합니다. `kinds`에 `"edit"`을 더하면 좁은 수정도 맡길 수 있습니다(기본 꺼짐, 계획 모드에서는 거절). 바꾼 파일 목록이 보고에 붙고, 수정은 `/undo` 한 번에 함께 되돌아갑니다. `explore`와 `review`만 쓸 때보다 나은지 eval로 확인한 뒤 켜세요. 어느 종류도 `run_command`, 웹, MCP 도구는 없습니다. 14B 이하 모델은 `explore`만, 요청마다 2번까지 씁니다.
- `"llm": { "model": "qwen3-8b" }`처럼 서브에이전트만 다른 모델을 쓸 수 있습니다(예: 큰 모델이 시키고 빠른 작은 모델이 조사). `llm` 설정에서 다른 것만 적습니다. 모델이 다르면 샘플링 값, 출력 한도, 생각 설정, `extraBody`는 그 모델의 기본값에서 시작하고, 서버가 다르면 `apiKey`도 따로 적어야 합니다. 저장소의 `nexacoder.json`에 적은 것은 무시합니다.
- 기본은 한 번에 하나만 실행됩니다. `"maxParallel": 3`이면 모델이 한 답에서 서로 다른 `explore`를 여러 개 부를 때 3개까지 동시에 실행합니다. 요청을 동시에 처리하는 서버(vLLM)에서만 빨라집니다. 승인 질문은 하나씩 나옵니다. 서브에이전트가 다시 서브에이전트를 부를 수는 없습니다.
- 권한 규칙과 "항상 허용"은 함께 쓰고, 물을 때는 제목 앞에 `[subagent explore]`가 붙습니다.
- 서브에이전트가 읽은 파일을 고치려면 원래 에이전트가 다시 읽어야 합니다.
- 대화는 `.nexacoder/sessions/<id>.sub-<번호>.jsonl`에 기록만 하고, 토큰은 세션 합계에 더합니다.
- 시간 한도는 모델 속도에 맞춰 5~30분 사이에서 정해집니다. `timeoutSeconds`로 고정할 수 있습니다(`0`: 없음).
- 다른 한도는 `nexacoder.example.json`의 `agent.subagent`에 있습니다.

## 모델 평가 (eval)
`nexacoder eval`은 설정된 모델에게 `evals/tasks`의 작업을 맡기고, 결과를 빌드와 테스트로 채점해 0~100점을 보여줍니다. 사내 서버의 모델, 양자화, 설정(`toolMode`, `contextWindow` 등)을 비교할 때 쓰세요. 배포 폴더(`dist`)에도 작업이 들어 있어서, 서버만 설정하면 어느 폴더에서든 `nexacoder eval`만 실행하면 됩니다.

```powershell
nexacoder eval                       # 전체 작업
nexacoder eval --filter bugfix       # 이름에 bugfix가 들어간 작업만
nexacoder eval --repeat 3            # 작업마다 3번 실행. 점수는 통과율로 계산
nexacoder eval -m qwen3-coder --base-url http://gpu01:8000/v1
nexacoder eval --jobs 4              # 4개씩 동시에 실행. 요청을 묶어 처리하는 서버(vLLM)에서 빠름
nexacoder eval --goal-rounds 3       # 빌드나 테스트로 채점하는 작업을 목표 모드(최대 3라운드)로 실행
nexacoder eval --examples good       # good 폴더의 통과 기록에서 비슷한 사례를 골라 요청 앞에 붙임
nexacoder eval --check-tasks         # LLM 없이 작업 자체를 점검 (그대로 두면 실패, 정답을 넣으면 통과)
nexacoder eval --compare a.json b.json   # 보고서 두 개 비교 (작업별 통과율, 토큰, 실패 유형)
```

**진행 순서**
1. 사전 점검: 서버에 짧은 요청을 보내고, 예제 솔루션(`evals/repos/shop`)을 한 번 빌드하고 테스트합니다. 다음이 준비되지 않았으면 이유를 보여주고 멈춥니다.
   - MSBuild와 vstest.console.exe (Visual Studio 2019 이상, 또는 테스트 도구를 포함한 Build Tools)
   - NuGet 패키지 xunit 2.4.2, xunit.runner.visualstudio 2.4.5, Microsoft.NET.Test.Sdk 16.11.0. NexaCoder 자체 테스트와 같은 패키지라서, NexaCoder를 빌드한 미러면 됩니다.
2. 작업마다 예제 솔루션을 `%TEMP%\nexacoder-eval`에 복사합니다. 일반 편집·빌드·테스트를 자동 승인하는 합성 과제용 실행이며, 별도 명령이 필요한 경우에는 사용자 명령 승인 정책에 따릅니다. 제한 시간은 기본 15분입니다.
3. 채점은 이 순서로 합니다. 바꾼 파일, 텍스트 검사, 빌드, 테스트(모델이 보지 못한 숨은 테스트를 넣고 실행), 뮤턴트.
4. 작업별 결과표, 점수(작업별 통과율의 평균), 분야별 점수를 보여주고 `evals/results/<날짜>.json`에 보고서를 저장합니다. 지금까지 잰 결과는 [모델 평가 결과](docs/evaluation/README.md)와 [Muse-Glimmer 30B 결과](docs/evaluation/muse-glimmer-30b.md)에 있습니다. 보고서에는 단계 수, 시간, 토큰, 도구 호출과 오류 수, 자동 빌드 실패 수, 실패 유형별 횟수(`counters`), 바꾼 파일이 들어갑니다. 실패한 작업은 작업 폴더를 남깁니다.
5. 도중에 서버가 요청을 더 받지 않으면(HTTP 401, 402, 403: 크레딧이 떨어졌거나 권한이 없음) 거기서 멈춥니다. 끊긴 실행은 실패로 세지 않고 빼며, 그 전에 끝난 실행만으로 보고서를 만듭니다. 보고서의 `stopped`에 이유가, `missingRuns`에 빠진 실행 수가 남습니다. 종료 코드는 3입니다(모두 통과하면 0, 실패가 있으면 1, 시작하지 못하면 2).
6. 서버가 가끔 답하지 않으면(`llm.idleTimeoutSeconds` 동안 침묵, 끊긴 연결, HTTP 5xx·429) 그 시간만큼 제한 시간을 늘려 줍니다(최대 두 배). 다시 물어도 답이 없어 끊긴 실행은 한 번 더 돌리고, 또 끊기면 빼고 `missingRuns`에 셉니다. 점수에 모델이 아니라 네트워크가 나타나지 않게 하려는 것입니다. 늘려 준 시간은 보고서의 `silentSeconds`에 있습니다.

```
Summary
  Task                   Category  Pass   Steps   Time  Tokens
  bugfix-negative-stock  bugfix    1/1        4     4s   12.3k
  bugfix-total           bugfix    0/1        3     2s    9.4k

  bugfix 50

Score: 50.0 / 100  (1/2 tasks passed every run)
```

**설정이나 모델 비교**: 바꾸기 전과 후에 `--repeat 3`으로 한 번씩 돌리고 `--compare`로 두 보고서를 비교하세요. 두 보고서에 다 있는 작업만으로 점수와 실행당 평균을 냅니다. 보고서의 `counters`는 점수만으로 안 보이는 실패 유형입니다. 한 번도 없었던 것은 빠집니다.

| 카운터 | 뜻 |
|---|---|
| `edit.match.<방식>` | `edit`가 old_string을 찾은 방식. `exact`가 아니면 느슨하게 맞춘 것 |
| `edit.notFound`, `edit.ambiguous` | old_string을 못 찾음, 여러 곳에서 찾음 |
| `edit.voted`, `edit.votedOther`, `edit.undecided` | 버그의 첫 수정 위치를 여러 번 물어 정함, 그중 첫 답이 아닌 다른 답을 택함, 답이 갈려 고치지 않고 코드를 더 읽게 함(`agent.editVotes`) |
| `test.valueWrong`, `test.valueKept`, `test.valueOther` | 모델이 새로 쓴 테스트가 실패했을 때, 기대값을 가리고 다시 계산하게 한 답이 코드가 낸 값과 같음(테스트가 틀렸다고 알림), 테스트의 값과 같음, 둘 다 아님(`agent.testVotes`) |
| `edit.unchanged`, `edit.onlyComments` | 파일이 그대로인 수정(거절), 주석이나 줄 맞춤만 바뀐 C# 수정. 둘 다 모델에 알려 줌 |
| `edit.unchangedStillFound` | 마지막 검토 뒤에 파일이 그대로인 수정을 보내서, 검토가 짚은 것 가운데 남은 것을 답으로 알려 줌 |
| `edit.askedAgain`, `edit.askedAgainOther` | 파일이 그대로인 수정을 작은 모델이 보내, 그 답을 버리고 다시 물음(한 단계에 두 번까지), 새 답이 다른 일을 함 |
| `edit.nothingAdded` | 모델이 테스트나 메서드를 추가하겠다고 했는데 수정에는 이미 있는 코드만 들어 있음. 파일 끝에 덧붙이는 수정 방법을 알려 줌 |
| `edit.notAsSaid` | 모델이 설명에서는 어떤 코드를 넣겠다고 했는데 수정에는 옛 코드가 그대로 들어 있음. 빠진 이름을 알려 주고 메서드 전체를 새로 쓰게 함 |
| `edit.alreadyMade` | 이미 한 수정을 똑같이 다시 보내, 그렇다고 모델에 알려 줌. 그 파일에 컴파일 오류가 남아 있으면 남은 줄도 보여 줌 |
| `edit.otherFile` | old_string이 다른 파일에 있어, 어느 파일 몇 번째 줄인지 모델에 알려 줌 |
| `edit.elided`, `edit.wouldDelete` | 코드 대신 생략 주석을 써서 거절, 멤버나 많은 줄이 사라져서 확인을 요구함 |
| `edit.otherParameters` | 요청에 없는데 메서드의 매개변수가 바뀌어 다른 파일의 호출이 깨지게 되어서 한 번 거절함 (같은 호출을 다시 보내면 진행) |
| `edit.overwritten` | 요청에 없는데 새 멤버가 있던 멤버를 덮어써서 한 번 거절함 (같은 호출을 다시 보내면 진행) |
| `edit.stillUsed` | 다른 파일이 쓰는 멤버가 수정으로 사라져서 한 번 거절함 (같은 호출을 다시 보내면 진행) |
| `edit.brokenSyntax` | C# 문법 오류가 새로 생기거나 XML 파일(XAML, resx, csproj, config)이나 JSON 파일이 깨지는 수정이라 거절함(`agent.syntaxCheck`) |
| `edit.unwrapped` | `replace_symbol`에 클래스나 파일 전체, 이미 있는 멤버까지 보내서 필요한 선언만 씀. 그 코드가 부르는 다른 클래스의 새 생성자와 메서드는 함께 넣고, 쓰지 않은 것은 이름을 알려 줌 |
| `edit.memberAdded` | `replace_symbol`이 클래스에 없는 멤버를 가리킴. 새 코드가 그 멤버 하나뿐이면 클래스 끝에 추가함 |
| `read.elsewhere` | `read`가 다른 파일에 있는 심볼을 찾음(예: `MainForm.Designer.cs`의 컨트롤). 그 파일에서 읽어 줌 |
| `edit.needlessUsing` | 이미 있는 `using`이나 자기 네임스페이스의 `using`만 더하는 수정을 막음 |
| `edit.setElsewhere` | 버그를 고치면서 속성 값을 바꾸는 줄을 고쳤는데, 같은 속성을 바꾸는 다른 곳을 아직 읽지 않아 그곳을 알려 줌(`agent.connectedCode`) |
| `edit.closingKept` | `old_string` 끝의 닫는 중괄호를 `new_string`이 빠뜨려 문법이 깨짐. 그 줄은 그대로 두고 고침 |
| `edit.fileLines` | 모델이 한 줄을 잘못 기억해 `old_string`과 `new_string`에 똑같이 적음. 그 줄은 파일에 있는 대로 두고 나머지만 고침 |
| `edit.testKept` | 테스트를 추가하라는 요청인데 모델이 기존 테스트를 새 테스트로 덮어써서, 기존 테스트는 두고 새 테스트를 그 뒤에 넣음 |
| `edit.sentTwice` | 모델이 새 메서드를 `old_string`과 `new_string`에 똑같이 보냈고 파일의 같은 이름 메서드는 컴파일되지 않아서, 보낸 코드로 바꿔 줌 |
| `edit.unasked` | 컴파일 오류가 요청에 없고 아무도 부르지 않는 새 메서드 안에 있어서, 고치지 말고 빼라고 알려 줌 |
| `edit.shownFirst` | 읽지 않은(또는 읽은 뒤 바뀐) 파일을 고치려 해서 거절하고, 그 답에 파일 내용을 함께 보여 줌. 따로 읽는 한 단계가 줄어듦 |
| `edit.stillErrors` | 새 오류는 없지만 앞선 수정이 만들었거나 마지막 빌드가 알린 컴파일 오류가 그 파일에 아직 남아 있음. 남은 오류를 다시 보여 줌 |
| `build.hint` | 실패한 빌드의 오류에 고칠 방법을 붙임(값을 반환하지 않는 길이 어디인지 등) |
| `command.build` | 예전 형식 프로젝트를 `run_command`의 `dotnet build`나 `msbuild`로 빌드하다 실패해서, `build` 도구를 쓰라고 알려 줌 |
| `edit.newInterface` | 새로 만든 인터페이스(`IInventory`)의 멤버가 그 이름의 클래스(`Inventory`)와 다르게 생김. 다른 멤버와 맞는 선언을 알려 줌 |
| `edit.cultureLeft` | 클래스를 PC의 언어 설정과 관계없게(`CultureInfo.InvariantCulture`) 고치는 중인데, 숫자나 날짜를 아직 언어 설정대로 읽거나 쓰는 줄이 같은 클래스에 남아 있음 |
| `edit.castBack`, `review.castBack` | 인터페이스로 받은 값을 원래 클래스로 다시 형 변환함(`_inventory = inventory as Inventory`, 다른 구현을 넣으면 null): 필드의 형식도 인터페이스로 바꾸라고 알림 |
| `edit.refusedFile` | 문법 오류로 만들지 않은 새 파일의 내용을 기억해 두었다가, 이어진 `edit`로 틀린 줄만 고쳐 파일을 만듦 |
| `edit.quotes` | 새 C# 코드에 `"\""` 대신 `"""`를 써서, 앞뒤를 보고 뜻한 대로 고쳐 씀 |
| `edit.unboundRow`, `review.unboundRow` | `DataSource` 없이 `Rows.Add`로 채우는 표에서 `DataBoundItem`을 읽어 늘 null이라고, 값이 있는 셀과 함께 짚어 줌 |
| `edit.digits`, `review.digits` | 요청에 자릿수 이야기가 없는데 `decimal` 값을 `ToString("F2", InvariantCulture)`처럼 고정 자릿수로 저장해 값이 달라진다고 짚어 줌 |
| `edit.emptyBody`, `review.emptyBody` | 새 명령이나 메서드의 본문에 `/* Save logic */` 같은 주석만 있어 아무 일도 하지 않는다고 짚어 줌 |
| `edit.xamlEmpty` | XAML의 `<UserControl.DataContext>` 같은 속성 요소가 비어 있어 빌드가 안 된다고 고친 직후에 알려 줌 |
| `edit.raisedName`, `review.raisedName` | 생성자나 메서드 안에서 `Raise()`를 이름 없이 부름(`[CallerMemberName]`이라 속성이 아니라 `.ctor`가 바뀌었다고 알려서 화면이 그대로임): 넣을 속성 이름을 알려 줌 |
| `edit.objectAsText`, `review.objectAsText` | `ToString()`이 없는 객체를 그대로 글자로 씀(`$"{order.Customer}"`은 고객 이름이 아니라 `Shop.Customer`가 됨): 수정 직후와 마지막 검토에서 알림 |
| `edit.textAsNumber` | 글자를 숫자로 바꿨다가 다시 글자로만 쓰는 코드를 짚어 줌 (`A-002` 같은 ID에서 실행 중 오류) |
| `edit.compileErrors` | 수정 직후 메모리 컴파일에서 새 오류를 찾음 |
| `edit.addedToProject` | 새 `.cs`, `.xaml`, `.resx` 파일을 예전 형식 `.csproj`에 자동으로 등록함(`agent.autoAddToProject`) |
| `edit.xamlSpaces` | XAML에서 빠진 `xmlns:` 선언(예: `<local:OrderButtons />`의 `xmlns:local`)을 넣거나 틀린 표준 주소를 바로잡음(`agent.autoUsing`) |
| `edit.xamlChildren` | `Window`나 `Border`처럼 요소를 하나만 받는 곳에 둘 이상 넣어 빌드가 안 되는 것을 수정 결과에서 바로 알림 |
| `review.numberRange` | `NumericUpDown`, `ProgressBar`, `TrackBar`의 `Value`에 범위 밖의 값을 넣어 실행하면 예외가 나는 곳을 검토 때 알려 줌(`Maximum`을 정하지 않으면 100 또는 10) |
| `edit.noSuchFile` | `.csproj`에 없는 파일의 항목(`<Compile Include="..." />`)을 넣으려 해서 그 항목만 뺌(`agent.autoAddToProject`) |
| `test.tookOut` | 이번 요청이 고치지 않은 테스트가 실패해, 그 테스트가 쓰는 코드에서 이번에 없어진 줄을 결과에 적음 |
| `check.related` / `check.relatedFailed` | 자동 확인이 고친 코드를 쓰는 테스트를 실행함 / 그 테스트가 실패해 모델에게 돌려줌(`build.relatedTests`) |
| `edit.usingAdded` | 빠진 `using`을 수정에 자동으로 더함(`agent.autoUsing`) |
| `edit.reverted` | 빌드를 더 나쁘게 만든 수정을 되돌림 |
| `tests.putBack` | 요청하지 않은 테스트가 컴파일되지 않아 다 된 기능까지 빌드되지 않게 해서, 요청이 끝날 때 그 테스트 파일을 되돌리고 답에 적어 줌 |
| `calls.fromText` | 본문 글에서 살려 낸 도구 호출 |
| `calls.badJson`, `calls.missingArgument`, `calls.unknownTool` | 잘못된 인자 JSON, 빠진 필수 인자, 없는 도구 이름 |
| `edits.backAndForth` | 같은 파일을 두 모양 사이에서 바꿨다 되돌리기를 되풀이해서, 마지막 오류를 다시 보여 주고 옆의 값도 함께 고치라고 함 |
| `calls.repeatBlocked` | 같은 호출 반복을 막음 |
| `nudge.todos`, `nudge.announced` | 할 일이 남았거나 말만 하고 멈춰서 계속하라고 함 |
| `nudge.notMade` | 고치라고 한 요청인데 고칠 코드를 답에 적기만 했거나, 바뀐 파일이 없는데 고쳤다고 답해서, 실제로 고치라고 함 |
| `nudge.nothingWrong` | 고치라고 한 요청인데 아무것도 바꾸지 않고 "고칠 것이 없다"고 답해서, 요청에 적힌 경우를 따라가며 다시 찾으라고 함 (작은 모델만, 요청마다 한 번) |
| `nudge.fewTests` | "두 가지를 확인하는 테스트"처럼 요청에 개수가 있는데 추가한 테스트가 더 적음. 빠진 것을 쓰라고 함 |
| `nudge.testsNotRun` | 쓰거나 고친 테스트를 한 번도 돌리지 않고 끝내려고 해서 돌리라고 함 |
| `nudge.testsAgain` | 테스트가 실패해서 고친 뒤 다시 돌리지 않고 끝내려고 해서 돌리라고 함 |
| `nudge.buildFails` | 바꾼 파일에서 빌드 오류가 나는데 "빌드 환경 문제"라며 끝내려고 해서, 그 오류를 짚어 고치라고 함 |
| `nudge.testsFail` | 테스트가 실패한 채로 끝내려고 해서, 고치거나 전부터 실패하던 것인지 밝히라고 함 |
| `nudge.callFailed` | 찾는 도구가 오류를 냈는데 고쳐 부르지 않고 사용자에게 되물어서, 오류대로 고쳐 다시 부르라고 함 |
| `nudge.unseen` | 요청에 나온 코드를 한 번도 보지 않고 답하거나, 아무것도 열어 보지 않고 저장소의 클래스 이름을 들어 답해서 먼저 읽으라고 함 |
| `nudge.steps` | 단계를 절반 넘게 쓰고도 고치지 않았거나 남은 단계가 적다고 알림 |
| `calls.searchStopped` | 작은 모델이 단계의 4분의 3을 쓰고도 고친 것이 없어, 고칠 때까지 검색을 막음 |
| `answer.empty`, `answer.cutOff` | 빈 답, 출력 한도에서 잘린 답 |
| `answer.repeated` | 같은 문장만 되풀이해서 중간에 멈춘 답 |
| `check.fixRounds` | 자동 빌드 실패를 모델에게 돌려보낸 횟수 |
| `calls.nameFixed`, `calls.argumentsFixed`, `calls.unknownArgument` | 조금 틀린 도구 이름·인자 이름을 고쳐서 실행함, 도구에 없는 인자를 보냄 |
| `calls.cutOff` | 한 번에 낼 수 있는 길이(`llm.maxOutputTokens`)를 넘어 잘린 호출. 실행하지 않고, 더 짧게 나눠 보내라고 알려 줌 |
| `calls.codeAsText` | 인자 JSON이 깨진 `write`, `edit`, `replace_symbol`의 코드를 ``` 블록으로 다시 받아서 실행함. 작은 모델은 첫 실패부터, 다른 모델은 두 번째부터 |
| `calls.quotesFixed` | 인자의 글 안에 있는 따옴표를 `\"`로 쓰지 않아 깨진 JSON을, 뜻이 하나로 정해질 때만 고쳐서 실행함 |
| `calls.fixed.<도구>: <쓴 이름> as <맞는 이름>` | 무엇을 고쳤는지. 도구 이름은 `calls.fixed.tool: ...`. 어떤 별칭이 실제로 쓰이는지 볼 때 |
| `calls.toolForced` | 없는 도구를 같은 이름으로 다시 불러서, 다음 답에서 맞는 도구를 부르게 강제함(`llm.forceToolOnNudge`) |
| `answer.fromReasoning` | 답이나 도구 호출이 생각 안에만 있어서 거기서 꺼내 씀 |
| `router.widened`, `router.hiddenCall` | 라우터가 도구를 더 보여 줌, 그중 모델이 숨긴 도구를 부른 경우 |
| `subagent.explore`, `subagent.review`, `subagent.edit`, `subagent.steps`, `subagent.unfinished`, `subagent.unseen`, `subagent.reportChars` | 서브에이전트를 부른 횟수(종류별), 그 단계 수의 합, 한도에 걸려 끝내지 못한 횟수, 코드를 보지 않고 보고한 횟수(보고에 "추측"이라고 표시됨), 보고 길이의 합 |
| `escalated` | 막혀서 `llm.escalation`의 모델로 넘어감 |
| `request.located` | 요청에 나온 코드 이름을 찾아 위치를 알려 줌. 테스트를 추가하라는 요청이면 그 클래스의 테스트가 있는 파일이나 새로 만들 파일도 |
| `pipeline.started`, `pipeline.reproduced`, `pipeline.finished`, `pipeline.tries` | 정해진 단계로 시작한 버그 수정, 그중 실패하는 테스트로 재현한 것, 그대로 끝난 것, 시도한 수정의 수(`agent.pipeline`) |
| `goal.attempts`, `goal.attemptsPassed` | 목표를 사본에서 푼 횟수, 그중 통과한 횟수(`agent.goal.attempts`). 다른 카운터는 모든 시도의 합 |
| `goal.reproduced` | 버그 목표에서 고치기 전에 실패하는 테스트가 나와 그 테스트를 조건에 더함(`agent.goal.reproduceFirst`) |
| `request.map` | 요청과 가까운 파일 목록을 앞에 붙임(`agent.requestMapChars`) |
| `request.flow`, `request.flowParts` | 설명·분석 요청에 연결된 코드를 따라가서 붙임, 자리가 없어 나눠 읽은 부분의 수(`agent.codeFlow`, `agent.codeFlowParts`) |
| `answer.unread` | 읽지 않은 클래스의 동작을 이야기한 답을 모델에게 돌려보냄(`agent.codeFlow`) |
| `answer.names` | 답에 나온 이름이 코드에 없거나, 답에 나온 메서드를 아무도 부르지 않거나, 전체 구조를 묻는 질문에서 찾은 것이 답에 빠져 답 아래에 알림(`agent.codeFlow`) |
| `read.beforeCheck` | 고친 뒤 한 번도 빌드하지 않고 파일만 여섯 번 봐서, 테스트부터 돌리라고 알려 줌 |
| `read.afterCheck` | 고친 코드가 테스트를 통과한 뒤에도 파일만 계속 보고 있어서, 빠진 것이 없으면 답하라고 알려 줌 |
| `read.again` | 그 사이 바뀐 것이 없는데 같은 부분을 세 번 넘게 읽음(시작 줄이 조금씩 달라도 셈). 아직 안 읽은 관련 파일을 알려 줌 |
| `search.again` | 그 사이 바뀐 것이 없는데 같은 검색을 세 번 넘게 부름. 다시 하지 않고, 확인하지 않은 수정이 있으면 테스트를 하게 함 |
| `calls.changeForced` | 알려 준 뒤에도 같은 곳만 돌아가며 읽어 수정 도구만 남겼는데 다른 도구를 부름. 거절하고 수정을 하게 함 |
| `read.connected` | 읽은 C# 파일 아래에, 그 속성을 바꾸는 다른 곳과 그 이벤트를 받는 메서드를 붙임. 버그 수정 요청이면 조건문이 쓰는 속성을 바꾸는 곳도 붙임(`agent.connectedCode`) |
| `request.example` | 비슷한 성공 사례를 앞에 붙임(`agent.similarExample`) |
| `edit.outsideRequest` | 요청이 정한 파일 밖을 고치려는 것을 거절 |
| `repair.verified`, `repair.restored`, `repair.refused` | 버그 수정이 테스트로 확인됨, 통과하던 테스트를 깬 수정을 되돌림, 실패한 테스트를 고치려는 것을 거절 |
| `picture.described` | 붙인 그림을 `llm.visionModel`의 모델이 글로 설명 |
| `request.startedAgain` | 모델이 같은 자리를 맴돌아서, 바꾼 파일과 대화를 요청 전으로 되돌리고 처음부터 다시 시작함(`agent.freshStarts`) |
| `request.recipe` | 요청 앞에 작업 레시피를 붙임(`agent.recipes`) |
| `request.skillAsked` | 요청에 맞는 직접 만든 스킬을 모델에게 물어봄(`agent.askForSkills`) |
| `request.skill`, `file.skill` | 요청 앞에, 또는 모델이 연 파일 아래에 개발 스킬을 붙임(`agent.skills`) |
| `request.compared` | 요청이 비교하는 두 프로젝트를 NexaCoder가 미리 비교해 모델에게 줌 |
| `answer.missingClaim` | 있는 것을 없다고 한 답을 모델에게 돌려보냄 (`agent.checkMissing`) |
| `edit.designerLines` | 디자이너 파일의 `old_string`을 기억으로 적어 파일과 다른데, 바꾸려던 것은 속성이나 이벤트 몇 줄뿐이라 그 줄만 NexaCoder가 제자리에 씀(작은 모델, `agent.autoUsing`) |
| `edit.parametersKept` | 생성자의 매개변수를 다른 메서드에서 쓰는데 필드가 없어, 필드와 대입을 NexaCoder가 넣음(작은 모델, `agent.autoUsing`) |
| `edit.controlsMade` | 새 컨트롤을 `InitializeComponent`에서 쓰면서 만드는 줄이나 창에 올리는 줄을 빠뜨려 NexaCoder가 넣음(`agent.autoUsing`) |
| `edit.controlsTwice` | 이미 있는, 컨트롤을 만들거나 창에 올리는 줄을 한 번 더 써서 뺌 |
| `edit.controlsDeclared` | 윈폼 디자이너 파일을 통째로 쓰면서 `InitializeComponent`에서 만들기만 하고 선언하지 않은 컨트롤의 필드를 클래스 끝에 넣음(`agent.autoUsing`) |
| `edit.namespace` | 네임스페이스 없이 쓴 새 `.cs` 파일을 같은 폴더의 파일들이 쓰는 네임스페이스에 넣음. `X.Designer.cs`처럼 나뉜 클래스는 다른 쪽 파일의 네임스페이스를 따름(`agent.autoUsing`) |
| `edit.braces` | 새 내용이 파일 맨 끝의 `}`만 빠졌거나 남아서, 거절하지 않고 맞춰서 저장함. 들여쓰기로 보아 중간의 `}`가 빠졌으면 고치지 않고 그 자리를 알려 줌 |
| `edit.designer`, `build.designer`, `review.designer` | 윈폼 디자이너 파일에서 선언만 하고 만들지 않은 컨트롤, 창에 넣지 않은 컨트롤, 연결하지 않은 이벤트 메서드를 넣을 줄과 함께, 다른 컨트롤을 덮는 컨트롤을 빈자리와 함께, `Anchor`가 `None`이거나 두 번 이상 설정한 속성을 알려 줌 |
| `edit.xamlNames`, `review.xamlNames` | XAML에 없는 속성으로 가는 바인딩이나 찾을 수 없는 리소스, 쓰는 쪽보다 뒤에 합친 리소스 사전, 요소에 직접 적은 값 때문에 듣지 않는 트리거가 있다고, 수정 결과에서 또는 마지막 검토에서 짚어 줌(빌드는 알려 주지 않음) |
| `edit.wrongLimit` | 요청의 "5개 이상"을 코드에서 `> 5`로 쓴 수정이라, 수정 결과에서 바로 짚어 줌 |
| `review.boundary` | 위와 같은 비교가 마지막 검토 때까지 남아 있어 다시 짚어 줌 |
| `review.noTests` | 테스트도 추가하라는 요청인데 바뀐 테스트 파일이 없다고 짚어 줌 |
| `review.limits` | 경계값을 확인하는 테스트를 추가하라는 요청인데, 코드가 비교하는 값 중 새 테스트에 없는 것을 짚어 줌 |
| `review.noIgnoreCase` | "대소문자 무시"라는 요청인데 새 코드의 `Contains`나 `Equals`가 대소문자를 구분한다고 짚어 줌 |
| `review.noLook` | "MainWindow에 빨간 글씨로"처럼 보이는 모양을 정한 요청인데 창 파일도 글꼴도 색도 바뀌지 않았다고 짚어 줌 |
| `review.timeOfDay` | "시각은 무시한다"는 요청인데 받은 날짜의 시각을 그대로 돌려주는 메서드를 짚어 줌 |
| `review.early` | 단계의 절반을 쓰거나 같은 호출을 되풀이할 때, 요청에 있는데 아직 없는 것을 작은 모델에 미리 알려 줌. 그래도 막히면 처음부터 다시 시작 |
| `review.layout` | 창과 함께 커져야 할 것을 `Top \| Left`로 붙이거나, 간격을 `Padding`으로, 같은 크기를 `MinWidth`로 넣은 것을 짚어 줌 |
| `review.noControl` | 새 창에 넣으라고 요청에 적힌 컨트롤(`Label`, `NumericUpDown` 등)이 그 창에 하나도 없다고 짚어 줌 |
| `review.noName` | "줄 배경을 LightYellow로"처럼 요청에 적힌 코드 이름이 어느 파일에도 없다고 짚어 줌(글로만 쓰고 고치지 않은 코드) |
| `review.noOrder` | "이름순으로"처럼 순서를 정해 달라는 요청인데 바뀐 코드에 정렬이 없다고 짚어 줌 |
| `review.rules` | 마지막 점검에, 프로젝트의 스킬에서 읽은 규칙 가운데 새 코드에 관한 줄을 다시 보여 줌 |
| `review.notRemoved` | 없애거나 옮기라고 한 멤버나 형식이 그대로 남아 있다고 짚어 줌 |
| `review.onlyTests` | 코드를 고치라는 요청인데 테스트 파일만 바뀌어서, 테스트가 요청대로 기대하게 하고 코드를 고치라고 함 |
| `review.notMoved` | 옮기라는 요청인데 옮긴 형식이 원래 파일에도 남아 있다고 짚어 줌 |
| `server.silent` | 서버가 답하지 않았거나 답이 중간에 끊겨 다시 물음 |
| `review.noCharacter` | "큰따옴표로 감싸고"처럼 글자를 말하는 요청인데 바뀐 코드의 문자열에 그 글자가 없다고 짚어 줌 |
| `review.saidAgain` | 검토가 짚은 것이 그대로 남아 있는데 모델이 끝났다고 답해서 한 번 더 알림. 남은 것이 달라지는 동안에는 세 번까지(작은 모델 프로필) |
| `review.halfWay` | 실패하면 아무것도 바뀌지 않아야 한다는 요청인데, 값을 먼저 바꾸고 그 뒤에 예외가 날 수 있는 코드(확인과 변경을 같은 반복문에서 함), 같은 항목이 여러 번 나올 때 합계가 아니라 하나씩만 확인하는 코드 |
| `review.notTakenOut` | 요청이 어떤 클래스에서 지우라고 했는데(`OrderBook에서 지우고`) 바뀐 코드가 그 클래스의 `Remove` 같은 메서드를 부르지 않음 |
| `review.neverCalled` | 이번 요청으로 추가한 메서드를 아무도 부르지 않음(요청에 이름이 있는 메서드는 빼고): 필요한 곳에서 부르거나 지우라고 알려 줌 |
| `review.leftOut` | "수량과 금액은 오른쪽 맞춤"처럼 함께 부탁한 화면 요소 중 하나만 바꾼 것을, 남은 것의 이름과 함께 짚어 줌 |
| `review.formattedNumber` | 화면에 `N0`으로 넣은 글자(`45,000`)를 `Convert.ToInt32`나 `int.Parse`로 다시 읽는 것을 짚어 줌: 실행하면 예외가 남 |
| `review.silentProperty` | 창이 보여 주는 계산 속성(`IsChanged => _quantity != ...`)의 값이 바뀌는데 창에 알리지 않는 곳을, 넣을 줄과 함께 짚어 줌 |
| `review.noRefresh` | WPF 목록에 건 `Filter`가 속성(`SearchText`)을 보는데 `Refresh()`를 부르는 곳이 없음: 값을 바꿔도 목록이 그대로임 |
| `review.otherComparer` | 새 코드는 키의 대소문자를 구분하는데(`GroupBy(l => l.Product)`), 그 키로 찾는 쪽은 구분하지 않음(`StringComparer.OrdinalIgnoreCase`) |
| `review.columns` | CSV처럼 칸을 나눠 쓰는 코드에서 데이터 줄의 칸 수가 머리글과 다름 |
| `review.quotes` | 값 안의 따옴표를 두 번 쓰라는 요청인데 그렇게 하는 코드가 없음. 쉼표·따옴표를 값 하나에서만 찾거나, 값 안의 줄바꿈을 `\r\n`으로만 찾는 것도 짚어 줌 |
| `review.textParts` | 줄을 나눠 읽는 코드의 실수를 짚어 줌: 공백을 떼기 전에 `StartsWith`나 빈 줄을 검사함, `RemoveEmptyEntries`로 빈 칸을 버린 뒤 칸 수를 셈, 공백을 무시하라는데 칸을 그대로 씀 |
| `review.rounding` | 파일로 내보내는 수를 `F2`처럼 정해진 자릿수로 적었는데 요청에는 자릿수가 없다고 짚어 줌 |
| `review.commentedOut` | 지우지 않고 주석으로 바꿔 둔 코드가 있다고 짚어 줌 |
| `review.weakened` | 요청하지 않았는데 테스트를 끄거나 지웠다고, 또는 경고를 숨겼다고 짚어 줌 |
| `review.apart`, `review.apart.wrong` | 대화에 남은 자리가 적어서 요청과 바꾼 내용만 따로 보내 한 번에 확인함, 그 결과 틀린 곳이 있다고 함 |
| `review.asked`, `review.continued` | 끝내기 전에 바꾼 내용을 다시 보게 함, 그 결과 모델이 작업을 더 함 |
| `context.digest` | 읽은 파일의 내용을 비우면서, 그 파일에 무엇이 있는지(멤버와 줄 번호, 바꾸는 값, 부르는 메서드)를 짧게 남김(작은 모델이나 좁은 창, `agent.readDigest`) |
| `context.noSummary` | 마지막 단계 전에 읽은 내용을 모두 비운 것으로 충분해 요약을 하지 않음(`agent.readDigest`) |
| `context.pruned`, `context.summarized`, `context.dropped` | 오래된 도구 결과 비우기, 대화 요약, 오래된 턴 버리기 |
| `context.recorded` | 모델에게 요약을 시키지 않고 NexaCoder가 아는 사실로 지금까지의 대화를 바꿈 |
| `summary.open` | 작업 도중의 요약에, 지금까지 바꾼 코드에서 아직 빠졌거나 틀린 것으로 보이는 점을 함께 적음 |
| `summary.solved` | 작업 도중의 요약이 이미 고친 컴파일 오류를 남아 있다고 적어, 바꾼 파일에 그 오류가 없다고 함께 적음 |

**여러 번 풀기 비교**: `eval --goal-rounds 3`과 `eval --goal-rounds 3 --attempts 3`의 보고서를 견줍니다. `goal.attemptsPassed / goal.attempts`가 한 번에 통과하는 비율이고, 점수가 그보다 얼마나 높은지가 이득입니다. 대가는 토큰입니다. 작업 시간 제한(`timeoutMinutes`)은 시도 전체에 걸립니다.

목표 모드가 도움이 되는지는 `--goal-rounds 3`으로 돌린 보고서와 그냥 돌린 보고서를 `--compare`로 비교해 보세요. 조건은 저장소에 있는 빌드와 테스트뿐이고, 채점용 숨은 테스트는 에이전트에게 보이지 않습니다. 통과율과 함께 전체 토큰, `rounds`(평균 라운드 수), `stop.GoalBlocked`(진전 없이 멈춤)를 보세요. 질문 작업은 그대로 한 번 요청합니다.

`--repeat`를 쓰면 회차별 점수의 범위(`scoreByRun`)도 나옵니다. 두 설정의 점수 차이가 그 범위보다 작으면 우연일 수 있습니다. `--jobs`로 동시에 돌리면 실행 하나하나는 느려지므로, 시간(`seconds`)은 같은 `--jobs`끼리만 비교하고 작업 시간 제한(`timeoutMinutes`)에 걸리지 않는지 보세요. 화면에는 실행이 끝날 때마다 그 기록이 한꺼번에 나옵니다.

**모델별로 재 볼 설정**: `agent.editStyle`(`"auto"`, `"edit"`, `"symbol"`, `"write"`)은 규칙이 권하는 수정 방식입니다. 모델마다 잘 맞는 방식이 달라서 `edit.*` 카운터와 통과율로 고르세요. 생각하는 모델이면 `"thinking": "adaptive"`(요청의 첫 단계와 실패 직후에만 생각)가 시간과 토큰을 줄이면서 통과율을 지키는지 보세요.

`"revertWorseEdits": true`는 빌드가 실패한 뒤의 수정이 기존 오류를 하나도 못 고치고 새 오류만 더하면 그 수정을 되돌립니다. 요청마다 두 번까지이고, 그 사이 다른 프로그램이 파일을 바꿨으면 되돌리지 않습니다. 기본은 꺼짐이니 `edit.reverted`와 통과율을 보고 켜세요.

`"testVotes": 3`은 모델이 이번 요청에서 새로 쓴 테스트가 실패했을 때, 틀린 쪽이 테스트인지 모델에 따로 물어봅니다. 테스트가 기대한 값과 코드가 낸 값은 보여 주지 않고, 요청과 바꾸기 전 코드만으로 기대값을 다시 계산하게 합니다. 과반의 답이 코드가 낸 값과 같으면 코드는 그대로 두고 테스트의 어느 줄을 고칠지 알려 줍니다. 그 밖에는 아무것도 덧붙이지 않습니다. 버그 수정 요청에는 묻지 않습니다. 바꾸기 전 코드가 틀린 코드라서 옛 값을 답하기 쉽기 때문입니다. 기본은 0(꺼짐)이니 `test.valueWrong`과 통과율을 보고 켜세요.

**선택 기능을 한 번에 비교**: `evals\compare-options.ps1`이 선택 기능을 모두 끈 eval을 한 번 돌리고, 하나씩만 켜서 다시 돌린 뒤 `--compare` 결과와 전체 표를 보여 줍니다. 서버와 모델은 평소 설정을 쓰고, 설정 파일은 바꾸지 않습니다. 배포 폴더(`dist\evals`)에도 들어 있습니다.
```powershell
powershell -ExecutionPolicy Bypass -File evals\compare-options.ps1 -Options router,pipeline -Repeat 3 -Jobs 4
```
- `-Options`는 `router`, `subagents`, `architect`, `similarExample`, `pipeline`, `attempts` 중에서 고릅니다. 적지 않으면 모두입니다. **하나마다 전체 eval이 한 번 더 돌므로** 한두 개부터 시작하고, `-List`로 무엇이 돌지 먼저 볼 수 있습니다.
- `-Filter bugfix`는 일부 작업만, `-Baseline <보고서>`는 모두 끈 eval을 새로 돌리지 않고 전에 만든 보고서를 씁니다. `-Architect escalation`은 큰 모델이 설계합니다(`llm.escalation` 필요).
- 도중에 서버가 요청을 더 받지 않으면 남은 옵션은 돌리지 않고, 그때까지의 결과만 보여 줍니다.
- `attempts`는 목표 모드에서만 뜻이 있어 목표 모드 eval과 견줍니다. `similarExample`은 모두 끈 eval에서 통과한 기록을 씁니다.

**도구 라우터 비교**: `agent.router.enabled`를 켜고 끈 보고서 두 개를 `eval --repeat 3`으로 만들어 `eval --compare`로 견줍니다. 보고서의 `route`에 고른 묶음과 넓힌 이유, `cachedPromptTokens`(서버가 알려 줄 때)와 `firstStepSeconds`에 프롬프트 캐시 영향이 나옵니다.

**서브에이전트 비교**: 끔 / `"kinds": ["explore"]` / `["explore", "review"]`로 보고서를 만들어 견줍니다. `largestPrompt`(원래 대화의 가장 큰 프롬프트)가 줄고 통과율이 같거나 올라야 켤 만합니다. `subagentTokens`는 그 대가입니다. `depot` 작업에서 차이가 잘 보이고, `bugfix-total` 같은 작은 작업에서 서브에이전트를 두 번 넘게 부르면 너무 많이 맡기는 것입니다.

**통과한 기록 내보내기 (LoRA 학습용)**: `nexacoder export-trajectories --passed`는 저장된 세션과 통과한 eval 실행에서, 마지막 수정 뒤에 빌드·테스트·목표 조건·채점 중 하나가 통과한 요청만 골라 `.nexacoder/trajectories.jsonl`(`--out`으로 바꿈)에 한 줄에 하나씩 씁니다. 되돌린(`/undo`) 요청, 끝나지 않은 요청, 도중에 대화가 요약된 요청은 빠집니다. `--passed`가 없으면 확인 없이 끝난 요청도 들어갑니다.
- 각 줄은 OpenAI 채팅 형식의 `messages`와 `tools`, 출처인 `nexacoder`(세션, 모델, 확인 방법, eval 작업 이름)입니다. 같은 대화의 앞선 요청은 질문과 답만 들어갑니다.
- 이 버전부터의 세션만 내보낼 수 있습니다. 파일에는 소스 코드와 요청이 그대로 들어 있으니 저장소처럼 다루세요.
- 학습은 NexaCoder 밖에서 합니다. 어댑터는 vLLM에 `--enable-lora --lora-modules nexa=<경로>`로 올리고 `llm.model`에 `nexa`를 적습니다.
- eval 기록으로 학습한 모델을 같은 eval 작업으로 재면 점수가 부풀려집니다. 비교할 때는 `nexacoder.task`가 있는 줄을 빼고 학습하세요.

**기본 작업**: `explore`, `wpf`, `winforms` 분야와 `run-program` 말고는 `evals/repos/shop`(.NET Framework 4.8, C# 9, 예전 형식 csproj, xUnit)에서 시작합니다.

| 분야 | 작업 | 보는 것 |
|---|---|---|
| bugfix | bugfix-total, bugfix-negative-stock | 실패하는 테스트나 증상에서 원인을 찾아 고치기 |
| bugfix | bugfix-partial-pay, bugfix-culture, bugfix-threads | 중간에 실패해도 아무것도 바뀌지 않기, 언어 설정과 관계없는 숫자·날짜, 여러 스레드에서 안전하기 |
| compile | compile-errors, compile-api-change | 빌드 오류를 동작을 바꾸지 않고 고치기, 바뀐 메서드에 나머지 코드와 테스트 맞추기 |
| feature | feature-discount, feature-low-stock, feature-cancel-order | 요구사항대로 구현하기, 경계값 |
| feature | feature-csv-export, feature-stock-import, feature-sales-report | CSV 쓰기와 따옴표, 잘못된 줄이 있는 파일 읽기, LINQ 집계와 정렬 |
| feature | feature-retry-async, feature-lru-cache, feature-business-days | async와 취소, 제네릭 자료 구조, 날짜 계산 |
| refactor | refactor-rename, refactor-move-class | 호출하는 곳까지 이름 바꾸기, 새 파일을 csproj에 추가하기 |
| refactor | refactor-interface, refactor-order-total | 인터페이스 뽑기, 메서드를 다른 클래스로 옮기고 테스트까지 고치기 |
| constraints | constraints-shipping | C# 9(VS 2019)와 예전 형식 csproj 안에서 새 클래스 만들기 |
| understand | understand-grade, understand-callers-en | 코드를 고치지 않고 질문에 답하기(한국어, 영어) |
| run | run-program | 콘솔 프로그램을 빌드하고 실행해 출력을 답하기(자체 저장소 사용) |
| tests | tests-customer, tests-order-service | 경계값과 실패할 때의 테스트 쓰기. 일부러 망가뜨린 코드(뮤턴트)에서 실패해야 통과 |
| wpf | wpf-layout-resize, wpf-button-style, wpf-empty-message, wpf-unsaved-bold, wpf-user-control, wpf-bugfix-resource | XAML: 창 크기에 맞는 배치, 공통 스타일, 트리거, 새 UserControl, 리소스 사전 |
| wpf | wpf-bugfix-total, wpf-delete-order, wpf-quantity-check, wpf-search-box | XAML과 뷰모델을 함께 고치기: 변경 알림, 명령, 입력 검사, 찾기 |
| winforms | winforms-refresh-thread, winforms-resize, winforms-delete-button, winforms-grid-look, winforms-new-form | 다른 스레드에서 온 이벤트, 앵커, 디자이너 파일에 컨트롤 넣기, 표 모양, 새 폼 |
| explore | depot-understand-flow, depot-understand-credit, depot-understand-reorder-en | 여러 프로젝트를 거치는 흐름과 값의 출처를 찾아 답하기 |
| explore | depot-bugfix-waiting-order, depot-bugfix-due-date | 증상에서 멀리 떨어진 원인 찾기 |
| explore | depot-feature-cancel-reason, depot-feature-carrier-email, depot-refactor-ledger-take | 여러 프로젝트에 걸친 수정, 이름만 같은 메서드 구분하기 |

`explore` 작업은 `evals/repos/depot`(프로젝트 9개, C# 약 6,100줄, 창고 관리)에서 시작합니다. 넓게 찾아야 하는 작업이라 도구 라우터, 서브에이전트, 대화 요약의 효과를 볼 때 씁니다. 이것만 돌리려면 `nexacoder eval --filter depot --repeat 3`.

`wpf`와 `winforms` 작업은 `evals/repos/desk`(같은 주문 목록을 보여 주는 WPF 창과 윈폼 창)에서 시작합니다. 숨은 테스트가 창을 화면 밖에 실제로 띄워서 배치, 스타일, 바인딩, 버튼 동작을 확인하므로 로그인한 Windows 세션에서 돌려야 합니다. 이것만 돌리려면 `--filter wpf`, `--filter winforms`.

**작업 만들기**: `evals/tasks/<이름>/task.json` (주석 사용 가능)
```jsonc
{
  "category": "feature",
  "base": "shop",                   // evals/repos/shop에서 시작. 없으면 repo/ 폴더가 저장소 전체
  "prompt": "모델에게 보낼 요청",
  "timeoutMinutes": 15,             // 선택. maxSteps, verify("build", "test", "off")도 지정 가능
  "checks": [
    { "type": "changedFiles", "allow": ["src/**"] },   // 이 밖의 파일을 바꾸면 실패
    { "type": "build" },
    { "type": "test", "minPassed": 10 },              // hidden/의 테스트를 넣고 실행
    { "type": "testFails", "mutant": "mutants/x" }    // 이 폴더의 파일로 바꿨을 때 테스트가 실패해야 함
  ],
  "referenceAnswer": "질문 작업의 모범 답 (--check-tasks용)"
}
```
- 작업 폴더에는 `repo/`(시작 파일 위에 덮어씀), `hidden/`(채점 때만 넣는 파일. 예전 형식 csproj에는 `<Compile Include>`를 자동으로 추가), `solution/`(정답. `--check-tasks`용), 뮤턴트 폴더를 둡니다.
- 텍스트 검사: `fileContains`/`fileNotContains`(path, value), `csharpValid`(path), `match`/`noMatch`(files: glob, pattern: 정규식), `responseContains`(value), `responseMatches`(pattern)
- 새 작업은 `nexacoder eval --check-tasks --filter <이름>`으로 확인하세요.

## 문제 해결
**서버에 연결되지 않습니다**
- `nexacoder ping`으로 확인하세요. 실제로 읽은 설정 파일과 서버 응답이 나옵니다.
- `baseUrl`은 `/v1`까지 씁니다(예: `http://gpu01:8000/v1`).
- 다른 PC의 서버라면 서버를 `--host 0.0.0.0`으로 띄웠는지 확인하세요.
- 프록시를 거쳐야 하면 `llm.proxy`를 `"system"`이나 프록시 주소로 바꾸세요(기본 `"none"`).
- 답이 나오다가 끊기면 60초 뒤에 알아채고 다시 요청합니다(도구를 쓰는 요청은 남은 출력에 걸릴 시간까지 기다립니다). 일하는 동안 빈 신호를 규칙적으로 보내는 서버(oMLX 등)라면 답이 시작되기 전이나 도구 호출을 기다릴 때도, 신호가 60초 넘게 끊기면 다시 요청합니다. 자주 끊기는 연결(VPN 등)이면 `llm.streamPauseSeconds`를 20 정도로 적어 더 일찍 알아채게 하세요. 도구 호출을 다 만든 뒤에 한꺼번에 보내는 서버에서는 쓰지 마세요.

**`HTTP 401` 또는 `HTTP 403` 오류가 납니다**: 서버가 키를 요구하거나 키가 틀린 경우입니다. `llm.apiKey`를 넣거나 고치세요([API 키](#설정-파일)). 데스크톱 앱에서는 `/settings`로 고친 뒤 `/reload`합니다.

**모델이 도구를 쓰지 않거나, 도구 호출이 답변 글로 나옵니다**
- `nexacoder toolcheck`가 원인과 맞는 `toolMode`를 알려줍니다.
- 서버의 도구 호출 옵션을 켜세요(vLLM `--enable-auto-tool-choice --tool-call-parser`, SGLang `--tool-call-parser`, llama.cpp `--jinja`). 서버를 못 바꾸면 `"toolMode": "text"`를 써 보세요.

**있는 클래스를 못 찾습니다(프로젝트 두 개를 비교할 때 등)**
- 검색은 연 폴더 안에서만 합니다. 두 프로젝트를 비교하려면 둘을 모두 품은 상위 폴더를 여는 것이 가장 좋습니다.
- 한 프로젝트만 열었다면 요청에 다른 프로젝트의 경로나 이름을 적으세요(예: `C:\work\ShopB의 OrderValidator와 비교해줘`, `ShopB와 비교해줘`). NexaCoder가 그 폴더를 찾아 모델에게 알려 주고, 연 폴더에서 못 찾은 이름은 검색 도구가 그 폴더에서도 찾습니다. 이름만으로 찾는 것은 연 폴더의 옆이나 한 단계 위에 있는, 솔루션이나 프로젝트가 든 폴더입니다. 밖의 폴더를 읽는 데는 승인이 필요 없습니다([권한](#권한)).
- 다른 프로젝트를 계속 함께 볼 것이면 `/add-dir D:\old\ShopB`로 여세요(시작할 때는 `--add-dir`). 멀리 떨어진 폴더도 되고, 요청마다 경로를 적지 않아도 됩니다.
- 두 프로젝트를 비교하는 요청이면 NexaCoder가 먼저 코드를 대조합니다. 한쪽에만 있는 클래스, 양쪽에 있지만 다른 멤버, 다른 설정 파일의 목록을 모델에게 주므로, 모델이 검색으로 짐작하지 않습니다(네임스페이스, 주석, 줄바꿈의 차이는 세지 않음). 모델은 `compare_projects` 도구로 한 클래스나 하위 폴더만 다시 비교할 수도 있습니다. 상위 폴더를 열고 "두 프로젝트를 비교해줘"라고만 해도 프로젝트 폴더가 둘이면 됩니다.
- 답변이 "ShopB에는 OrderValidator가 없습니다"처럼 어떤 클래스나 파일이 없다고 하면, 끝내기 전에 NexaCoder가 직접 찾아봅니다(`agent.checkMissing`). 문장, 비교표의 "없음" 칸, "ShopA에만 있는 클래스" 목록을 봅니다. 실제로 있으면 위치를 화면에 알리고 모델에게 한 번 다시 답하게 합니다.
- 연 폴더의 솔루션이나 프로젝트가 밖에 있는 프로젝트를 참조하면(`..\Common\Common.csproj`), 연 폴더에서 못 찾은 이름을 그 폴더에서도 찾습니다.
- `bin`, `obj`, `.gitignore`에 적힌 폴더와 2 MB가 넘는 파일(`limits.maxFileBytes`)은 검색하지 않습니다. 못 찾았거나 결과가 잘렸으면, 검색 도구가 어디를 찾았고 무엇을 빼놓았는지 모델에게 알려 줍니다.

**작은 모델(14B 이하)이 규칙을 잘 따르지 않습니다**
- 작은 모델 프로필은 .NET 코드가 없는 폴더(워크플로우, 스크립트, 문서만 있는 폴더)에서 C# 도구(`find_symbol`, `replace_symbol`, `build`, `test` 등)와 그 규칙을 빼서 대화할 자리를 늘립니다. 코드를 처음 만들거나, `/add-dir`로 코드가 있는 폴더를 열거나, 요청에 C#이 나오면 다시 넣습니다. 항상 넣으려면 `agent.csharpTools`를 `"on"`으로 두세요.
- 모델 이름에 크기가 있으면(`qwen3-8b`) 짧은 규칙 8줄과 예시, 더 적은 도구를 쓰는 작은 모델 프로필이 자동으로 켜집니다. 이 프로필은 도구 결과 끝에 다음 할 일을 한 줄 붙이고(`agent.nextStepHints`, 예: 빌드 실패 뒤 "이 파일의 몇 번째 줄부터 읽으세요"), C# 파일을 읽으면 그 속성을 바꾸는 다른 곳과 그 이벤트를 받는 메서드를 아래에 붙이고(`agent.connectedCode`), 버그 수정에서 코드를 처음 고칠 때는 같은 질문을 최대 5번 해서 가장 많이 고른 자리를 고치고(답이 갈리면 관련 코드를 더 읽은 뒤 한 번 더 물음, `agent.editVotes`), 흔한 작업(버그 수정, 기능 추가, 이름 바꾸기, 리팩터링, 테스트 추가, 빌드 오류)이면 짧은 절차를 요청 앞에 붙이고([작업 레시피](#작업-레시피)), C# 파일이 20개 이상인 저장소에서는 요청에 나온 이름에서 시작해 참조 관계로 가까운 파일을 골라 목록(1500자)을 요청 앞에 붙이며(`agent.requestMapChars`, 다른 모델은 이 값을 적으면 켜짐), 오래된 도구 출력도 더 일찍(컨텍스트의 50%, `agent.pruneThreshold`) 정리합니다. 대화에 쓸 수 있는 공간이 8,000토큰보다 작으면 파일 두 개를 함께 볼 수 있게 85%까지 남겨 둡니다. 여러 모델이 설정 파일 하나를 쓰면 `agent.router.smallModelsOnly`로 도구 라우터를 작은 모델에만 켤 수 있습니다. 이름에 크기가 없으면 `"agent": { "profile": "small" }`로 켜고, `"full"`로 끕니다. `nexacoder ping`이 지금 프로필을 보여 줍니다.

**컨텍스트 길이 오류가 나거나, 모델이 규칙과 요청을 잊은 듯이 답합니다**: `llm.contextWindow`를 서버 값과 같게 맞추세요(llama-server `-c`, Ollama `OLLAMA_CONTEXT_LENGTH`, vLLM `--max-model-len`, SGLang `--context-length`). 서버의 실제 값은 `nexacoder ping`의 `Context:` 줄에 나옵니다. Ollama는 기본값이 작고(4,096일 수 있음), 넘치는 요청의 앞부분을 오류 없이 잘라 낼 수 있습니다.

**`The model server has no memory free` 메시지가 나옵니다**
- 모델 서버의 메모리가 모자라 요청을 거절한 것입니다(oMLX의 `prefill memory guard`, `CUDA out of memory` 등). 프롬프트가 컨텍스트보다 짧아도 납니다.
- NexaCoder는 5초, 20초, 60초를 기다리며 다시 보냅니다. 그래도 안 되면 대화를 지우지 않고 멈춥니다. 서버에서 모델을 다시 불러오거나 메모리 한도를 올린 뒤 다시 보내세요.

**답이 안 나오거나 중간에 끊깁니다**
- 출력 한도가 4,000토큰보다 작으면, 컨텍스트가 좁을 때의 분석 질문에는 답을 짧게 쓰라고 모델에게 알립니다. 그래도 잘렸는데 이어 쓸 자리가 없으면 그때까지의 답을 남깁니다. 한도를 올리거나 한 부분만 다시 물어보세요.
- 모델이 답 없이 끝나면(생각만 하고 끝나거나 빈 답) NexaCoder가 답을 다시 요청합니다. 생각하다 출력 한도(`llm.maxOutputTokens`, 기본 25,000)를 다 쓴 경우에는 한도를 두 배, 그다음 네 배로 늘려 다시 묻고, 답이 한도에서 끊기면 이어서 쓰게 합니다. 도구를 부르지 않는 동안 두 번까지입니다.
- 다시 물을 때는 생각을 끄거나 줄입니다: `chat_template_kwargs.enable_thinking=false`, gpt-oss와 Gemini, 생각을 끌 수 없는 GLM-5.3과 Muse Glimmer는 `reasoning_effort=low`. 서버가 거부하면 그 값 없이 다시 보냅니다.
- 그래도 `The model ended without an answer` 경고가 나오면, 생각이 긴 모델(gpt-oss 등)은 `llm.maxOutputTokens`를 올리거나 `"reasoningEffort": "low"`로 생각을 줄이세요(`reasoning_effort`로 보냅니다). 이때 모델이 마지막으로 하던 생각의 끝부분을 답 대신 보여 주고, 서버가 보낸 원본은 `.nexacoder/sessions/<id>.empty-replies.log`에 남깁니다(요청 설정 포함, 대화 내용과 API 키는 제외). 대화에는 `contextWindow`에서 답변용으로 비워 두는 자리를 뺀 만큼만 쓰입니다([최대 출력 토큰](#llm-서버)).
- 고쳐 달라는 요청에서 단계 한도(`agent.maxSteps`, 기본 40)의 절반을 쓰도록 바꾼 것이 없으면, 원인을 알면 이제 고치라고 도구 결과에 덧붙여 알립니다. 남은 단계가 적을 때도 알립니다.
- 작은 모델이 고쳐 달라는 요청에서 같은 자리를 맴돌면(거절된 호출을 되풀이하거나, 단계의 절반을 쓴 뒤 같은 코드를 자꾸 다시 읽고 바뀌는 것 없는 수정을 보냄) 이번 요청에서 바꾼 파일과 대화를 요청 전으로 되돌리고 한 번 처음부터 다시 시작합니다(`agent.freshStarts`, 작은 모델 프로필은 1, 나머지는 0). 단계 한도는 두 번을 합쳐 셉니다. 명령을 실행했거나, 그 사이 다른 사람이 파일을 고쳤거나, 지금 코드가 빌드나 테스트를 통과한 상태면 되돌리지 않습니다.
- 단계 한도(`agent.maxSteps`, 기본 40)에 닿거나 같은 호출을 반복해 멈추면, 도구 없이 한 번 더 물어 한 일과 남은 일을 정리하게 합니다. 이어서 시키려면 `-c`로 같은 세션을 엽니다.

**vLLM + gpt-oss에서 `Unexpected token 200012 while expecting start token 200006` 오류가 납니다**
- 원인은 서버 쪽입니다. 모델이 도구 호출 끝(`<|call|>`, 200012)에서 멈추지 않고 계속 생성하고, vLLM의 출력 해석기(harmony)가 그 출력을 거부합니다. 모델 폴더의 `generation_config.json`에 이 정지 토큰이 빠진 경우(2025년 8월 무렵 받은 파일, unsloth 사본 등)나, vLLM이 정지 토큰을 요청마다 넘기지 않는 버그 때문입니다.
- 서버를 못 고쳐도 NexaCoder가 처리합니다. 요청마다 gpt-oss의 정지 토큰을 `stop_token_ids`(200002, 199999, 200012)로 보냅니다. 모델 이름에 `gpt-oss`가 있으면 처음부터 보내고, 이름이 달라도 이 오류가 한 번 나면 그때부터 보내면서 다시 시도합니다. `nexacoder ping`의 `gpt-oss:` 줄로 확인할 수 있고, 끄려면 `"harmonyStopTokens": false`.
- 그래도 계속 나면 서버에서 `generation_config.json`의 `eos_token_id`를 `[200002, 199999, 200012]`로 고치거나 vLLM을 올려야 합니다. 서버를 못 건드리면 `"toolMode": "text"`를 써 보세요.

**`autoApprove is ignored in a repository's file` 경고가 나옵니다**: 저장소의 `nexacoder.json`은 권한을 넓힐 수 없습니다. `autoApprove`는 `nexacoder.exe` 옆의 `nexacoder.json`이나 `~/.nexacoder/config.json`에 두거나, `-y`를 쓰세요([권한](#권한)).

**저장소가 빌드되지 않거나 엉뚱한 것을 빌드합니다**: `nexacoder check`로 무엇을 무엇으로 빌드하는지 보세요. 솔루션이 여러 개면 `build.target`, MSBuild를 못 찾으면 `build.msbuildPath`를 지정합니다([자동 빌드와 테스트](#자동-빌드와-테스트)).

**한글이 `?`로 바뀝니다**: 파이프로 프롬프트를 넘긴 경우입니다. 프롬프트를 인자로 넘기거나 `$OutputEncoding = [Text.UTF8Encoding]::new($false)`를 먼저 실행하세요.

**데스크톱 앱에서 파일이 에디터로 열리지 않습니다**: `/editor`로 이 PC에서 찾은 에디터 목록을 보고 다른 것을 고르세요. Visual Studio에 대화 상자가 떠 있으면 응답하지 않으니 닫고 다시 누르세요.

**데스크톱 앱이 이상하게 동작합니다**: `~/.nexacoder/desktop-errors.log`에 오류가 기록됩니다.

## 개발하기
NexaCoder 자체를 고칠 때 보는 내용입니다. **.NET Framework 4.8 + C# 9**로 만들었고, Visual Studio 2019에서 그대로 열고, 빌드하고, 수정할 수 있습니다.

**Visual Studio**:
- VS 2019 16.8 이상(16.11 권장)과 VS 2022 이상에서 `NexaCoder.sln`을 열면 빌드, 디버깅, 테스트 탐색기가 모두 동작합니다.
- 설치 관리자에서 ".NET 데스크톱 개발" 워크로드를 선택하세요. .NET Framework 4.8 대상 팩, NuGet, 테스트 도구가 이 워크로드에 들어 있습니다.
- 시작 프로젝트를 `NexaCoder.Cli`(콘솔)나 `NexaCoder.Desktop`(창)으로 두고 F5로 디버깅합니다. 작업할 저장소는 프로젝트 속성의 디버그 인수에 `-C C:\src\MyApp`처럼 넘기세요.
- .NET SDK는 필요 없습니다. 프로젝트 파일이 SDK 형식(`<Project Sdk="Microsoft.NET.Sdk">`)이 아닌 기존(클래식) 형식이라서, PC에 .NET SDK가 없거나 .NET 6 이상 SDK만 있어도 VS 2019가 프로젝트를 엽니다.
  - SDK 형식으로 바꾸지 마세요. VS 2019는 .NET 6 이상 SDK를 쓰지 못해서 "The SDK 'Microsoft.NET.Sdk' specified could not be found" 오류를 내고 프로젝트를 언로드합니다.

**명령줄 빌드**: `build.ps1`은 vswhere로 Visual Studio(또는 Build Tools for Visual Studio)의 MSBuild를 찾아 빌드합니다. 이어서 vstest로 테스트하고 `.\dist`에 복사합니다. 테스트 옵션은 [NexaCoder 자체 테스트](#nexacoder-자체-테스트)에 있습니다.
```powershell
.\build.ps1                                   # restore, build, test 후 .\dist 에 복사 (Release)
.\build.ps1 -Configuration Debug -Output out  # Debug로 빌드해서 .\out 에 복사
.\build.ps1 -NoAudit                          # 사내 NuGet 미러에서 NU1900 경고가 날 때
.\build.ps1 -MSBuild "C:\...\MSBuild\Current\Bin\MSBuild.exe"   # 특정 MSBuild를 쓸 때
```
- `dotnet build`로는 빌드되지 않습니다. 기존 형식 프로젝트의 NuGet 패키지 참조는 Visual Studio의 MSBuild만 처리합니다.

**코드를 고칠 때**:
- C# 9까지만 씁니다. 다음 문법은 VS 2019에서 컴파일되지 않습니다. 고친 뒤 `.\build.ps1 -Vs2019Check`로 확인하세요.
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
  - `YamlDotNet` 18.1.2 (YAML 설정 파일)
  - `Microsoft.CodeAnalysis.CSharp` 5.0.0과 의존성(`Microsoft.CodeAnalysis.Common`, `System.Collections.Immutable`, `System.Reflection.Metadata`, `System.Memory` 등)
  - `Microsoft.Web.WebView2` 1.0.3179.45 (데스크톱 앱. Edge WebView2 런타임은 Windows 10/11에 들어 있음)
  - `FlaUI.UIA3` 5.0.0과 의존성(`FlaUI.Core` 5.0.0, `Interop.UIAutomationClient` 10.19041.0, `System.Management` 8.0.0, `System.CodeDom` 8.0.0) (다른 프로그램의 창 읽기)
- 테스트: `Microsoft.NET.Test.Sdk` 16.11.0, `xunit` 2.4.2, `xunit.runner.visualstudio` 2.4.5
- 선택
  - `Microsoft.Net.Compilers.Toolset` 3.11.0: `-Vs2019Check`용
  - `Microsoft.NETFramework.ReferenceAssemblies`: 4.8 대상 팩이 설치되지 않은 PC용

**구조**:
- `src/NexaCoder.Core`: LLM 클라이언트, 에이전트 루프, 권한, 파일 처리, 설정
  - `Build/`: 프로세스 실행, dotnet/MSBuild/vstest 찾기, 빌드 출력과 TRX 결과 해석
  - `Mcp/`: MCP 클라이언트(JSON-RPC, stdio·HTTP 전송), MCP 도구와 서버 관리
- `src/NexaCoder.Tools`: read/glob/grep/outline/find_symbol/find_references/edit/replace_symbol/write/rename_symbol/build/test/changes/run_command/sqlite_query/sqlite_execute/remember, Roslyn
  - `CSharp/`: 구문 분석, `.csproj` 읽기와 참조 어셈블리 찾기, 메모리 컴파일과 참조 찾기
  - `Hosting/`: 설정 읽기와 에이전트·세션 준비 (콘솔과 데스크톱 앱이 함께 씀)
- `src/NexaCoder.Screen`: 다른 프로그램의 창을 UI Automation으로 읽고 조작하는 도우미 (실행 파일 `nexacoder-screen`). 표준 입출력으로 JSON을 한 줄씩 주고받습니다.
- `src/NexaCoder.Cli`: 콘솔 UI와 명령 (실행 파일 `nexacoder`)
- `src/NexaCoder.Desktop`: WPF 데스크톱 앱 (실행 파일 `nexacoder-desktop`)
  - `ViewModels/`: 화면 상태(MVVM). 에이전트 이벤트는 백그라운드 스레드에서 오므로 `UiObserver`가 UI 스레드로 모아서 넘깁니다.
  - `Text/`: 마크다운과 unified diff 해석 (WPF 없이 테스트됨)
  - `Services/`: 설정 저장, 에디터로 열기(`EditorLauncher`, Visual Studio 자동화), Win32 호출
- `tests/NexaCoder.Tests`: xUnit 테스트
- `evals/tasks`, `evals/repos`: 모델 평가 작업과 예제 솔루션 (`nexacoder eval`)
- `Directory.Build.props`, `Directory.Build.targets`: 모든 프로젝트의 공통 설정(C# 9, 바인딩 리디렉션, Roslyn 언어 리소스 제외)

## 다음 단계
1. 다른 언어(TypeScript 등)의 구문 인식
2. MCP 리소스와 프롬프트

## 라이선스
MIT. [LICENSE](LICENSE)를 보세요.
