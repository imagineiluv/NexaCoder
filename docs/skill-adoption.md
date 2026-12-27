# NexaCoder 스킬 도입 검토 및 실험 가이드

목표: 소형 로컬 LLM에서도 개발 절차를 더 잘 따르도록 하되, 프롬프트가 길어지거나 외부 스킬이 실행 권한을 바꾸지 않게 한다. GitHub 스타 수는 모델 정확도나 보안의 증거가 아니다.

## 후보 5개

| 후보 | 적합한 업무 | 적용 방식 |
| --- | --- | --- |
| [Matt Pocock Skills](https://github.com/mattpocock/skills) | 문제 재현, TDD, 아키텍처 개선, 회고 | `Recipes`의 bug/feature/refactor/architecture를 이용해 짧은 단계로 적용. 큰 구조 개선에는 별도 설계 검토. |
| [Superpowers](https://github.com/obra/superpowers) | 설계, 계획, 테스트 우선, 격리 작업, 완료 검증 | 기존 계획·빌드·테스트 흐름에 필요한 원칙만 적용. 검증 엔진의 판정은 프롬프트가 아닌 코드로 강제. |
| [Anthropic Agent Skills](https://github.com/anthropics/skills) | 스킬 설계·평가, 문서·MCP·웹 업무 | `skill-creator`의 평가 방법을 참고. 필요한 업무에만 선택적으로 추가. |
| [UI UX Pro Max](https://github.com/nextlevelbuilder/ui-ux-pro-max-skill) | 화면 UX, 디자인 시스템, 접근성 | 명시적 UI 작업에 `ui` 레시피의 WPF/Blazor 공통 체크리스트만 선택. 외부 CLI·자동 다운로드는 설치하지 않음. |
| [Taste Skill](https://github.com/Leonxlnx/taste-skill) | 웹 UI의 시각적 위계, 가독성, 디자인 품질 | `ui` 레시피에서 시각적 위계·가독성 원칙을 선택 적용. WinForms/WPF 산업용 화면을 웹 스타일로 강제하지 않음. |

이번 변경은 위 방법에서 착안한 독자적인 짧은 개발 레시피를 적용하며, 외부 SKILL.md나 스크립트를 복사하거나 설치하지 않는다. NexaCoder에는 범용 SKILL.md 실행기 대신 `agent.recipes`, 프로젝트 `AGENTS.md`, 위키의 `recipe` 태그가 이미 있다. 런타임 권한은 Core 권한 정책이 계속 결정한다. 레시피가 명령을 제안해도 자동 승인, 비밀 파일 읽기, 패키지 설치, 네트워크 전송 등 권한이 추가되어서는 안 된다.

## 프로젝트별 선택형 UI 레시피 예시

아래처럼 사용자가 검토한 위키 페이지를 **해당 작업에만** 추가할 수 있다 (`README.md`의 작업 레시피 참조). 내장 `ui`/`architecture` 레시피는 수정 의도가 있는 해당 요청에만 고르고, `agent.recipes: off`면 끈다. 사용자 검토를 거친 위키 레시피로 제품별 대체·세부 지침을 지정할 수 있다. 범용 스타일을 제품 전체에 강제하거나 두 UI 스킬을 모든 변경에 주입하지 않는다. 기존 UI 작업의 디자인·시각 검증을 보조하며 자동으로 외부 도구를 실행하지 않는다.

```markdown
---
title: UI design review
tags: [recipe, UI 디자인, UX 개선, 화면 디자인, layout redesign]
---
1. Read the existing page/view, ViewModel and shared components. Identify the user's main workflow and failure states.
2. Keep the product's current design system and framework; improve hierarchy, spacing, contrast and keyboard focus before adding visual effects.
3. Check loading, empty, error, disabled, long Korean text and normal states. Preserve command bindings, data and safety-critical warning visibility.
4. Build, run the available UI tests and review the screen at its supported resolutions. Report screenshots only if actually captured; state what remains unverified.
```

## A/B 검증

1. 동일한 검증·권한 엔진 기준으로 기존 레시피(A)와 개선 레시피(B)만 다르게 빌드한다. 실제 운영/고객 코드나 자격증명 대신 기존 `evals/repos`와 별도 합성 사례를 쓴다. 두 빌드에서 `agent.recipes`는 `on`, 같은 로컬 모델·양자화·컨텍스트·샘플링·타임아웃·동시성으로 고정한다.
2. 각 버전에서 `nexacoder eval --repeat 3`을 실행한다. 버그, 기능, 리팩터링, 탐색 과제를 각각 비교한다. 동일 과제/실행 회수의 저장된 JSON으로 `nexacoder eval --compare a.json b.json`을 실행한다. `--check-tasks`로 채점 과제 자체를 먼저 검증한다. 중단·누락 실행은 성공으로 계산하지 않는다.
3. 정확한 숨은 테스트 통과율, 재현 테스트 정체성, 검증 없이 완료 주장한 횟수, 회귀 실패, 불필요한 변경, 토큰·실행 시간·재작업 횟수로 비교한다. 보안 회귀는 허용하지 않는다. UI는 별도 실제 화면/접근성 체크로 평가하고, 디자인 선호는 블라인드 비교한다.
4. 작은 합성 테스트를 통과했다고 모델의 문제 해결 능력이 개선되었다고 주장하지 않는다. 충분한 업무 과제(목표 50~100개)를 같은 조건에서 반복한 데이터로 기본 활성화 여부를 결정한다.

`RecipeTests`는 레시피 선택과 회귀 검증 지침이 포함되는지 확인한다. 실제 모델 실행과 native Windows/.NET Framework 테스트는 별도 검증이 필요하다.
