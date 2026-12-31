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

## 2026-12-31: 자리가 좁을 때 모델에게 요약을 시키지 않기

앞의 결과를 포함해 이 모델로 과제를 푼 32번을 모아 보니, 걸린 시간은 읽고 쓴 토큰 수로 거의 정확히 설명됐습니다. 대화를 요약한 실행만 훨씬 느렸습니다.

| | 실행 | 통과 |
|---|---|---|
| 요약이 없던 실행 | 18번 | 18번 |
| 요약이 있던 실행 | 14번 | 8번, 나머지 6번은 시간 초과 |

요약 한 번에 약 133초가 들었고 비워진 자리는 평균 1,010토큰이었습니다. 오래 걸리는 실행일수록 요약도 생기기 쉬우므로, 차이가 모두 요약 탓은 아닙니다.

그래서 코드를 바꾸는 요청에서는 NexaCoder가 아는 사실(바꾼 내용, 컴파일 여부, 마지막 시험 결과, 읽은 파일의 요지, 할 일 목록, 요청 원문)로 요약을 대신하게 했습니다. 자리가 꼭 모자라도록 창을 6,400토큰으로 줄이고, 과제 3개를 전과 후로 번갈아 한 번씩 풀었습니다. 둘 다 [PR 303](https://github.com/imagineiluv/NexaCoder/pull/303), [304](https://github.com/imagineiluv/NexaCoder/pull/304), [305](https://github.com/imagineiluv/NexaCoder/pull/305)를 더한 코드이고, 다른 점은 이 변경뿐입니다.

| 과제 | 전 (모델이 요약) | 후 (NexaCoder가 기록) |
|---|---|---|
| [feature-cancel-order](../../evals/tasks/feature-cancel-order) | 시간 초과, 900초, 요약 2번 | 통과, 355초, 기록 1번 |
| [bugfix-partial-pay](../../evals/tasks/bugfix-partial-pay) | 시간 초과, 900초, 요약 3번 | 시간 초과, 900초, 기록 4번 |
| [feature-stock-import](../../evals/tasks/feature-stock-import) | 시간 초과, 900초, 요약 3번 | 통과, 501초, 기록 1번 |
| **합계** | **0/3** | **2/3** |

- 이 좁은 창에서 요약은 8번 중 2번 원래 대화보다 길어졌습니다(1,737 → 1,820토큰, 1,966 → 2,046토큰).
- '후'의 `bugfix-partial-pay`는 고치기와 테스트를 마친 뒤 마지막 확인을 하다가 시간을 넘겼고, 고친 코드는 숨은 테스트를 통과합니다. '전'은 끊겼을 때 `bugfix-partial-pay`의 숨은 테스트 2개가 실패했고 `feature-stock-import`는 빌드되지 않았습니다.
- 기록 뒤에도 모델은 파일을 다시 읽습니다. `bugfix-partial-pay`에서는 같은 파일 3개를 적어도 세 번씩 읽었습니다.
- 창을 원래 크기(7,936토큰)로 두고 과제 5개를 풀었을 때는 5개 모두 통과했지만, 자리가 모자란 적이 없어 기록이 쓰이지 않았습니다. 이 변경의 효과로 볼 수 없습니다.

## 넣지 않은 것: 끝내기 전 검토를 서브에이전트에 맡기기

같은 과제 7개에서 5개가 통과해 '전'과 같았고, 검토가 끼어든 과제는 더 느렸습니다(`feature-discount` 395초 → 607초, `feature-stock-import` 428초 → 579초).
