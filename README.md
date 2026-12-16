# NexaCoder

로컬 LLM 서버(OpenAI 호환 `/v1/chat/completions`)에 붙어서 동작하는 가벼운 C# 코딩 에이전트입니다. [OpenCode](https://github.com/sst/opencode)의 구조를 참고했고, 폐쇄망에서도 빌드하고 실행할 수 있게 만들었습니다.

## 특징
- **로컬 LLM 전용**: llama.cpp `llama-server`, Ollama, vLLM, LM Studio를 지원합니다.
  - native tool calling을 쓰고, 모델이 도구 호출을 텍스트로 쓰는 경우(`<tool_call>`, Qwen3-Coder XML, JSON)도 파싱합니다.
  - `<think>` 블록과 `reasoning_content`는 본문과 분리해서 처리합니다.
- **C# 특화 (Roslyn)**:
  - `find_symbol`, `outline`, `read`의 `symbol` 옵션, `replace_symbol`
  - 수정할 때마다 문법을 검사하고, 새로 생긴 오류만 보고합니다.
  - C# 14 구문을 파싱합니다.
- **안전한 편집**:
  - 수정 전에 파일을 먼저 읽게 하고, 그 사이 파일이 바뀌면 감지합니다.
  - 공백이나 들여쓰기가 조금 달라도 매칭하고, 실패하면 가장 비슷한 위치를 알려줍니다.
  - CRLF, BOM, CP949 인코딩을 그대로 유지합니다.
  - diff를 보여주고 승인을 받은 뒤 적용하며, `/undo`로 되돌릴 수 있습니다.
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
- VS 2019 설치 관리자에서 ".NET 데스크톱 개발" 워크로드를 선택하세요. 이 워크로드에 .NET Framework 4.8 대상 팩이 포함됩니다.
- VS 2019와 .NET 6 이상 SDK(예: VS 2022)가 같은 PC에 있으면 "requires at least version 17.0.0 of MSBuild" 오류가 날 수 있습니다. 이때는 솔루션 폴더에 아래 `global.json`을 두세요. VS 2019에 포함된 .NET 5 SDK를 쓰게 됩니다.
  ```json
  { "sdk": { "version": "5.0.100", "rollForward": "latestFeature" } }
  ```

**dotnet CLI**: Visual Studio 없이 .NET SDK 5.0 이상만 있어도 빌드할 수 있습니다.
```powershell
.\build.ps1              # restore, build, test 후 .\dist 에 게시
.\build.ps1 -Vs2019Check # VS 2019 컴파일러(Roslyn 3.11)로 컴파일해서 C# 10 이상 문법이 섞였는지 검사
.\build.ps1 -NoAudit     # 사내 NuGet 미러에서 NU1900 경고가 날 때
```

**코드를 고칠 때**:
- C# 9까지만 씁니다. 다음 문법은 VS 2019에서 컴파일되지 않습니다.
  - file-scoped namespace, raw string(`"""`), collection expression(`[1, 2]`)
  - primary constructor, `required`, `record struct`, global using
- .NET Framework에는 `System.Index`와 `System.Range`가 없어서 `^1`과 `a..b`도 쓸 수 없습니다.
- 빠진 API(`Math.Clamp`, `Path.GetRelativePath`, `string.Contains(char)` 등)는 `src/NexaCoder.Core/Compat.cs`에 있습니다.
- `.editorconfig`가 C# 파일을 UTF-8(BOM)과 LF로 맞추고, 위 문법을 제안하지 않게 합니다.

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
nexacoder             # 대화 모드: /plan /build /undo /clear /status /exit
nexacoder run "OrderService.Submit에 null 체크 추가해줘"
nexacoder eval        # evals/tasks 로 모델과 설정 비교
```

Windows PowerShell 5.1은 파이프 출력 인코딩(`$OutputEncoding`)이 기본값 ASCII라서, 파이프로 프롬프트를 넘기면(`"..." | nexacoder run`) 한글이 `?`로 바뀝니다. 프롬프트는 인자로 넘기거나, 먼저 `$OutputEncoding = [Text.UTF8Encoding]::new($false)`를 실행하세요.

## 구조
- `src/NexaCoder.Core`: LLM 클라이언트, 에이전트 루프, 권한, 파일 처리, 설정
- `src/NexaCoder.Tools`: read/glob/grep/outline/find_symbol/edit/replace_symbol/write, Roslyn
- `src/NexaCoder.Cli`: 콘솔 UI와 명령 (실행 파일 `nexacoder`)
- `tests/NexaCoder.Tests`: xUnit 테스트
- `evals/tasks`: 모델 평가용 작업

## 다음 단계
1. build/test 실행 도구와 자동 수정 모드
2. 세션 재개와 요약 압축
3. 의미 분석 기반 참조 찾기(MSBuildWorkspace), 다른 언어, MCP

## 라이선스
MIT. [LICENSE](LICENSE)를 보세요.