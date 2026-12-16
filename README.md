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
- **의존성**: `Microsoft.CodeAnalysis.CSharp` 하나뿐입니다(테스트 제외).

## 빌드
.NET 8 SDK 이상이 필요합니다. 결과물은 .NET 8 이상 런타임이면 어느 버전에서나 실행됩니다.

**Visual Studio 버전**:
- 빌드에 Visual Studio는 필요 없습니다. `dotnet` CLI만 있으면 됩니다.
- Visual Studio 2019에서는 이 솔루션을 열 수 없습니다(.NET 6 이상 미지원). IDE로 열려면 VS 2022 17.8 이상이 필요합니다.
- VS 2019만 있는 PC라면 .NET 8 SDK zip을 복사해 압축만 풀어서 쓰면 됩니다. 설치나 관리자 권한이 필요 없습니다.
- 다른 PC에서 `-SelfContained`로 빌드한 `dist` 폴더를 복사해도 됩니다.
- NexaCoder가 **편집하는 대상 저장소**는 VS 2019나 .NET Framework 프로젝트여도 상관없습니다. Roslyn이 모든 C# 버전을 파싱합니다.

```powershell
.\build.ps1          # restore, build, test 후 .\dist 에 게시
.\build.ps1 -NoAudit # 사내 NuGet 미러에서 NU1900 경고가 날 때
```

**폐쇄망 NuGet**: 사내 미러에 아래 패키지가 있어야 합니다. 버전은 `Directory.Packages.props`를 보세요.
- `Microsoft.CodeAnalysis.CSharp` 5.0.0과 그 의존성
- 테스트용 xunit 2.9.3, xunit.runner.visualstudio 3.1.5, Microsoft.NET.Test.Sdk 17.14.1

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
