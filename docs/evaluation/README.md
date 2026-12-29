# 모델 평가 결과

`nexacoder eval`로 로컬 모델(`qwen3-vl-8b`)에게 코딩 과제를 맡기고, 빌드와 숨은 테스트로 채점한 결과입니다. 채점 방법은 [README의 모델 평가](../../README.md#모델-평가-eval)에 있습니다.

마지막 갱신: 2026-12-29 12:57

## 라운드별 결과

| 라운드 | 날짜 | 잰 코드 | 통과 | 기존 과제 9개 | 새 과제 28개 | 상태 |
|---|---|---|---|---|---|---|
| r12 | 12-24 | 당시 main (PR 123까지) | 19/29 (66%) | 19/29 (66%) | - | 끝남 |
| b14 | 12-25 | 당시 main (PR 123까지) | 3/17 (18%) | - | 3/17 (18%) | 끝남 |
| r15 | 12-25 | PR 191까지 쌓은 것 | 22/30 (73%) | 22/30 (73%) | - | 끝남 |
| r16 | 12-26 | PR 205까지 쌓은 것 | 11/28 (39%) | - | 11/28 (39%) | 끝남 |
| r17 | 12-26 | PR 231까지 쌓은 것 | 38/69 (55%) | 17/24 (71%) | 21/45 (47%) | 끝남, 5번 제외 |
| r18 | 12-27 | PR 249에 main을 합치기 전 | 35/57 (61%) | 21/29 (72%) | 14/28 (50%) | 끝남 |
| r20 | 12-29 | [PR 249](https://github.com/imagineiluv/NexaCoder/pull/249) `0739f75` | 16/25 (64%) | 6/9 (67%) | 10/16 (62%) | 57번 중 28번에서 멈춤, 3번 제외 |

- 라운드마다 돌린 과제와 횟수가 달라서 '통과' 칸끼리 바로 비교하면 안 됩니다. 같은 과제끼리는 아래 표로 비교하세요.
- 모델 서버가 두 번 모두 응답하지 않아 끊긴 실행은 '제외'로 세고 통과율에 넣지 않습니다.
- r20은 r18과 차이가 없어서 28번에서 멈추고, 개선이 들어간 r21을 먼저 재기로 했습니다. r21은 과제마다 한 번씩만 돌리며, 앞에서 실패했던 과제부터 돌립니다. 그래서 진행 중에는 통과율이 낮게 보일 수 있습니다.
- 모델의 답은 돌릴 때마다 달라집니다. 과제 하나의 1/1과 0/1은 우연일 수 있습니다.

## r20과 앞 라운드 비교

앞 라운드의 과제별 통과율로 같은 실행을 했을 때 기대되는 통과 수와 견줍니다.

| 비교 | 견준 실행 | 앞 라운드라면 | r20 |
|---|---|---|---|
| r18 → r20 | 25번 | 16.4번 통과 | 16번 통과 |

## 과제별 통과 수

`main` 칸은 r12와 b14를 합친 것입니다.

| 과제 | 분야 | main | r18 | r20 |
|---|---|---|---|---|
| [bugfix-negative-stock](../../evals/tasks/bugfix-negative-stock) | bugfix | 4/4 | 4/4 | 1/1 |
| [constraints-shipping](../../evals/tasks/constraints-shipping) | constraints | 3/3 | 3/3 | 0/1 |
| [depot-bugfix-due-date](../../evals/tasks/depot-bugfix-due-date) | explore | 0/3 | 0/3 | 0/1 |
| [depot-bugfix-waiting-order](../../evals/tasks/depot-bugfix-waiting-order) | explore | 3/4 | 3/4 | 1/1 |
| [feature-cancel-order](../../evals/tasks/feature-cancel-order) | feature | 2/3 | 1/3 | 1/1 |
| [feature-discount](../../evals/tasks/feature-discount) | feature | 3/3 | 2/3 | 1/1 |
| [feature-low-stock](../../evals/tasks/feature-low-stock) | feature | 1/3 | 3/3 | 1/1 |
| [refactor-move-class](../../evals/tasks/refactor-move-class) | refactor | 2/3 | 3/3 | 1/1 |
| [tests-customer](../../evals/tasks/tests-customer) | tests | 1/3 | 2/3 | 0/1 |
| [bugfix-culture](../../evals/tasks/bugfix-culture) | bugfix | 0/1 | 1/1 | 1/1 |
| [bugfix-partial-pay](../../evals/tasks/bugfix-partial-pay) | bugfix | 0/1 | 0/1 | 1/1 |
| [bugfix-threads](../../evals/tasks/bugfix-threads) | bugfix | 1/1 | 1/1 | 1/1 |
| [compile-api-change](../../evals/tasks/compile-api-change) | compile | 1/1 | 1/1 | 1/1 |
| [feature-business-days](../../evals/tasks/feature-business-days) | feature | 1/1 | 0/1 | 0/1 |
| [feature-csv-export](../../evals/tasks/feature-csv-export) | feature | 0/1 | 0/1 | 0/1 |
| [feature-lru-cache](../../evals/tasks/feature-lru-cache) | feature | 0/1 | 1/1 | 1/1 |
| [feature-retry-async](../../evals/tasks/feature-retry-async) | feature | 0/1 | 1/1 | 1/1 |
| [feature-sales-report](../../evals/tasks/feature-sales-report) | feature | 0/1 | 1/1 | 1/1 |
| [feature-stock-import](../../evals/tasks/feature-stock-import) | feature | 0/1 | 1/1 | 1/1 |
| [refactor-interface](../../evals/tasks/refactor-interface) | refactor | 0/1 | 0/1 | 0/1 |
| [refactor-order-total](../../evals/tasks/refactor-order-total) | refactor | 0/1 | 1/1 | 0/1 |
| [tests-order-service](../../evals/tasks/tests-order-service) | tests | 0/1 | 1/1 | 0/1 |
| [winforms-delete-button](../../evals/tasks/winforms-delete-button) | winforms | 0/1 | 0/1 | 1/1 |
| [winforms-grid-look](../../evals/tasks/winforms-grid-look) | winforms | 0/1 | 0/1 | - |
| [winforms-new-form](../../evals/tasks/winforms-new-form) | winforms | 0/1 | 0/1 | 0/1 |
| [winforms-refresh-thread](../../evals/tasks/winforms-refresh-thread) | winforms | 0/1 | 1/1 | - |
| [winforms-resize](../../evals/tasks/winforms-resize) | winforms | - | 0/1 | - |
| [wpf-bugfix-resource](../../evals/tasks/wpf-bugfix-resource) | wpf | - | 1/1 | 1/1 |
| [wpf-bugfix-total](../../evals/tasks/wpf-bugfix-total) | wpf | - | 1/1 | - |
| [wpf-button-style](../../evals/tasks/wpf-button-style) | wpf | - | 0/1 | - |
| [wpf-delete-order](../../evals/tasks/wpf-delete-order) | wpf | - | 1/1 | - |
| [wpf-empty-message](../../evals/tasks/wpf-empty-message) | wpf | - | 0/1 | - |
| [wpf-layout-resize](../../evals/tasks/wpf-layout-resize) | wpf | - | 1/1 | - |
| [wpf-quantity-check](../../evals/tasks/wpf-quantity-check) | wpf | - | 0/1 | - |
| [wpf-search-box](../../evals/tasks/wpf-search-box) | wpf | - | 0/1 | - |
| [wpf-unsaved-bold](../../evals/tasks/wpf-unsaved-bold) | wpf | - | 0/1 | - |
| [wpf-user-control](../../evals/tasks/wpf-user-control) | wpf | - | 0/1 | - |

## r20에서 실패한 실행

조치는 PR 251에 있고, 효과는 r21에서 잽니다.

| 과제 | 채점에서 걸린 것 | 원인 | 조치 |
|---|---|---|---|
| tests-customer | the agent did not finish within 15 minutes (and 2.3 more for the time the server did not answer)<br>build: Build FAILED: MSBuild Shop.sln (3.7s). 4 errors, 0 warnings. | 다른 프로젝트에서 바꿀 수 없는 `TotalSpent`에 값을 넣는 테스트를 쓰고, 빌드 오류를 끝내 못 고침 | 값을 넣을 수 있는 메서드를 이름으로 알려 줌 (PR 251) |
| constraints-shipping | build: Build FAILED: MSBuild Shop.sln (16.4s). 3 errors, 0 warnings. | 없는 파일 세 개를 프로젝트에 넣어 빌드를 깨뜨리고 "빌드 환경 문제"라며 끝냄 | 없는 파일은 넣지 않고, 자기가 깨뜨린 빌드로는 끝내지 못하게 함 (PR 251) |
| depot-bugfix-due-date | the agent did not finish within 15 minutes (and 1.1 more for the time the server did not answer)<br>build: Build FAILED: MSBuild Depot.sln (9.8s). 1 error, 0 warnings. \| src/Depot.Orders/OrderService.cs(63,32): error CS1061: 'Order'에는 'DueDate'에 대한 정의가 포함되어 있지 않고, 'Order' 형식의 첫 번째 인수를 허용하는 액세스 ... | `Order`에 없는 `DueDate`를 쓰려다 시간이 다 됨 | 그 속성이 있는 클래스와 찾아가는 길을 알려 줌 (PR 251) |
| feature-business-days | test: 1 failed: HiddenBusinessDaysTests.The_time_of_day_does_not_count | 시각은 무시하라는 요구를 빠뜨림 | 시각까지 돌려주는 줄을 알려 줌 (PR 251) |
| feature-csv-export | test: 1 failed: HiddenOrderCsvTests.Special_characters_are_quoted | 줄바꿈(`\n`)이 든 값을 따옴표로 감싸지 않음 | 빠진 경우를 알려 줌 (PR 251) |
| refactor-interface | test: 1 failed: InventoryTests.Quantities_must_be_positive | 클래스를 다시 쓰면서 수량 검사가 빠졌는데 테스트 없이 끝냄 | 고친 코드를 쓰는 테스트를 자동으로 돌림 (PR 251) |
| refactor-order-total | the agent stopped: MaxSteps<br>test: 1 failed: OrderServiceTests.Total_adds_price_times_quantity | `Total`을 `Order`로 옮긴 뒤 테스트를 엉뚱하게 고침 | `order.Total`로 쓰라고 알려 줌 (PR 251) |
| tests-order-service | build: Build FAILED: MSBuild Shop.sln (3.8s). 1 error, 0 warnings. \| tests/Shop.Tests/OrderServiceTests.cs(74,38): error CS1061: 'OrderService'에는 'Inventory'에 대한 정의가 포함되어 있지 않고, 'OrderService' 형식의 첫 번째 인수를 허... | 비공개라 읽을 수 없는 `service.Inventory`를 테스트에 쓰고 못 고침 | 어떤 변수를 만들어 어디에 쓸지 코드로 알려 줌 (PR 251) |
| winforms-grid-look | 제외: 모델 서버가 응답하지 않음 | - | - |
| winforms-new-form | the agent did not finish within 15 minutes (and 7.4 more for the time the server did not answer)<br>src/Desk.WinForms/OrderForm.Designer.cs is missing | `OrderForm.cs`에 빈 `InitializeComponent()`를 두고 디자이너 파일에 또 만들어, 겹친 자리를 못 찾고 시간이 다 됨 | 겹친 다른 하나의 위치를 알려 주는 수정 준비 중 (r21 빌드에는 없음) |
| winforms-refresh-thread | 제외: 모델 서버가 응답하지 않음 | - | - |
| winforms-resize | 제외: 모델 서버가 응답하지 않음 | - | - |

## 단위 테스트

모델 없이 도는 전체 테스트입니다(.NET Framework 4.8). 실패가 하나라도 있으면 코드를 올리지 않습니다.

| 커밋 | PR | 통과 | 실패 |
|---|---|---|---|
| `7883c56` | [251](https://github.com/imagineiluv/NexaCoder/pull/251) | 2,739 | 0 |
| `0de22c7` | [251](https://github.com/imagineiluv/NexaCoder/pull/251) | 2,730 | 0 |
| `61693f5` | [251](https://github.com/imagineiluv/NexaCoder/pull/251) | 2,726 | 0 |
| `34b0b96` | [251](https://github.com/imagineiluv/NexaCoder/pull/251) | 2,635 | 0 |
| `0739f75` | [249](https://github.com/imagineiluv/NexaCoder/pull/249) | 2,532 | 0 |

## 실행별 자료

실행 하나하나의 단계 수, 시간, 토큰, 도구 오류, 걸린 검사는 [runs.csv](runs.csv)에 있습니다. 원본 로그는 서버 주소와 PC 경로가 들어 있어 올리지 않습니다.
