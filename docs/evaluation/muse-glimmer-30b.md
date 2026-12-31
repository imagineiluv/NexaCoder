# Muse-Glimmer-1.5-30B 평가 결과

로컬 서버(oMLX, 2비트 양자화)의 `Muse-Glimmer-1.5-30B`에게 과제 7개를 맡긴 결과입니다. 컨텍스트가 8K뿐이라, 프롬프트와 도구 설명을 빼면 대화에 쓸 자리는 약 4,000토큰입니다. 과제마다 제한 시간은 15분이고, 서버가 응답하지 않은 시간은 제한에서 뺍니다. 채점 방법은 [README의 모델 평가](../../README.md#모델-평가-eval)에 있습니다.

## 2026-12-31: 읽은 내용을 얼마나 지울지 남은 자리로 정하기

- **전**: [PR 291](https://github.com/imagineiluv/NexaCoder/pull/291)까지의 코드(5123ab2). 80%가 차면 절반까지 지움
- **후 1**: `main` 081a07e에 이 변경을 더한 코드(07e8093). 남은 자리가 8,000토큰보다 적으면 85%가 찼을 때 75%까지만 지우고, 지운 파일은 요지를 남김
- **후 2**: 후 1에 끊긴 응답을 빨리 알아채는 [PR 304](https://github.com/imagineiluv/NexaCoder/pull/304)를 더한 코드

| 과제 | 전 | 후 1 | 후 2 |
|---|---|---|---|
| [feature-cancel-order](../../evals/tasks/feature-cancel-order) | 시간 초과, 900초 | 통과, 637초 | 통과, 381초 |
| [feature-csv-export](../../evals/tasks/feature-csv-export) | 통과, 680초 | 통과, 575초 | 통과, 611초 |
| [bugfix-partial-pay](../../evals/tasks/bugfix-partial-pay) | 시간 초과, 900초 | 통과, 786초 | 시간 초과, 900초 |
| [feature-discount](../../evals/tasks/feature-discount) | 통과, 395초 | 통과, 562초 | 통과, 453초 |
| [feature-stock-import](../../evals/tasks/feature-stock-import) | 통과, 428초 | 통과, 598초 | 시간 초과, 900초 |
| [feature-business-days](../../evals/tasks/feature-business-days) | 통과, 693초 | 통과, 715초 | 통과, 558초 |
| [depot-bugfix-waiting-order](../../evals/tasks/depot-bugfix-waiting-order) | 통과, 761초 | 통과, 678초 | 통과, 595초 |
| **합계** | **5/7**, 4,757초 | **7/7**, 4,551초 | **5/7**, 4,398초 |

시간은 서버가 응답하지 않은 시간(전 354초, 후 1 1,014초, 후 2 96초)을 뺀 값입니다.

- **통과 수가 늘었다고 할 수는 없습니다.** 후 1의 7/7은 후 2에서 되풀이되지 않았습니다. 과제마다 한 번씩만 돌렸으므로 과제 하나의 결과는 우연일 수 있습니다.
- 실패 4번은 모두 시간 초과이고, 고친 코드는 네 번 다 숨은 테스트를 통과했습니다. 4번 중 3번은 고치기를 끝낸 뒤 자체 검토(`agent.selfReview`)를 하다가 시간을 넘겼습니다.
- `edit`가 원문을 찾지 못한 실패는 전 3번, 후 1 2번, 후 2 0번입니다. '전'의 `bugfix-partial-pay`에서는 고칠 메서드의 원문이 지워진 뒤 모델이 없는 코드를 고치려 했습니다.

## 넣지 않은 것: 끝내기 전 검토를 서브에이전트에 맡기기

같은 과제 7개에서 5개가 통과해 '전'과 같았고, 검토가 끼어든 과제는 더 느렸습니다(`feature-discount` 395초 → 607초, `feature-stock-import` 428초 → 579초).
