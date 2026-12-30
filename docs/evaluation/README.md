# 모델 평가 결과

`nexacoder eval`로 로컬 모델(`qwen3-vl-8b`)에게 코딩 과제를 맡기고, 빌드와 숨은 테스트로 채점한 결과입니다. 채점 방법은 [README의 모델 평가](../../README.md#모델-평가-eval)에 있습니다.

마지막 갱신: 2026-12-29 19:03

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
| r21 | 12-29 | [PR 251](https://github.com/imagineiluv/NexaCoder/pull/251) `7883c56` | 21/35 (60%) | 7/9 (78%) | 14/26 (54%) | 37번 중 36번에서 멈춤, 1번 제외 |

- 라운드마다 돌린 과제와 횟수가 달라서 '통과' 칸끼리 바로 비교하면 안 됩니다. 같은 과제끼리는 아래 표로 비교하세요.
- 모델 서버가 두 번 모두 응답하지 않아 끊긴 실행은 '제외'로 세고 통과율에 넣지 않습니다.
- r20은 r18과 차이가 없어서 28번에서 멈추고, 개선이 들어간 r21을 먼저 재기로 했습니다. r21은 과제마다 한 번씩만 돌렸고, 평가에 쓰는 서버의 모델을 바꾸게 되어 35번에서 멈췄습니다. 다음 라운드부터는 모델이 달라서 r21까지의 숫자와 바로 견줄 수 없고, 기준을 새로 잽니다.
- 모델의 답은 돌릴 때마다 달라집니다. 과제 하나의 1/1과 0/1은 우연일 수 있습니다.

## r21과 앞 라운드 비교

앞 라운드의 과제별 통과율로 같은 실행을 했을 때 기대되는 통과 수와 견줍니다.

| 비교 | 견준 실행 | 앞 라운드라면 | r21 |
|---|---|---|---|
| r18 → r21 | 35번 | 20.4번 통과 | 21번 통과 |
| r20 → r21 | 25번 | 16.0번 통과 | 16번 통과 |

## 과제별 통과 수

`main` 칸은 r12와 b14를 합친 것입니다.

| 과제 | 분야 | main | r18 | r20 | r21 |
|---|---|---|---|---|---|
| [bugfix-negative-stock](../../evals/tasks/bugfix-negative-stock) | bugfix | 4/4 | 4/4 | 1/1 | 1/1 |
| [constraints-shipping](../../evals/tasks/constraints-shipping) | constraints | 3/3 | 3/3 | 0/1 | 1/1 |
| [depot-bugfix-due-date](../../evals/tasks/depot-bugfix-due-date) | explore | 0/3 | 0/3 | 0/1 | 0/1 |
| [depot-bugfix-waiting-order](../../evals/tasks/depot-bugfix-waiting-order) | explore | 3/4 | 3/4 | 1/1 | 1/1 |
| [feature-cancel-order](../../evals/tasks/feature-cancel-order) | feature | 2/3 | 1/3 | 1/1 | 0/1 |
| [feature-discount](../../evals/tasks/feature-discount) | feature | 3/3 | 2/3 | 1/1 | 1/1 |
| [feature-low-stock](../../evals/tasks/feature-low-stock) | feature | 1/3 | 3/3 | 1/1 | 1/1 |
| [refactor-move-class](../../evals/tasks/refactor-move-class) | refactor | 2/3 | 3/3 | 1/1 | 1/1 |
| [tests-customer](../../evals/tasks/tests-customer) | tests | 1/3 | 2/3 | 0/1 | 1/1 |
| [bugfix-culture](../../evals/tasks/bugfix-culture) | bugfix | 0/1 | 1/1 | 1/1 | 1/1 |
| [bugfix-partial-pay](../../evals/tasks/bugfix-partial-pay) | bugfix | 0/1 | 0/1 | 1/1 | 1/1 |
| [bugfix-threads](../../evals/tasks/bugfix-threads) | bugfix | 1/1 | 1/1 | 1/1 | 1/1 |
| [compile-api-change](../../evals/tasks/compile-api-change) | compile | 1/1 | 1/1 | 1/1 | 1/1 |
| [feature-business-days](../../evals/tasks/feature-business-days) | feature | 1/1 | 0/1 | 0/1 | 0/1 |
| [feature-csv-export](../../evals/tasks/feature-csv-export) | feature | 0/1 | 0/1 | 0/1 | 0/1 |
| [feature-lru-cache](../../evals/tasks/feature-lru-cache) | feature | 0/1 | 1/1 | 1/1 | 1/1 |
| [feature-retry-async](../../evals/tasks/feature-retry-async) | feature | 0/1 | 1/1 | 1/1 | 1/1 |
| [feature-sales-report](../../evals/tasks/feature-sales-report) | feature | 0/1 | 1/1 | 1/1 | 1/1 |
| [feature-stock-import](../../evals/tasks/feature-stock-import) | feature | 0/1 | 1/1 | 1/1 | 0/1 |
| [refactor-interface](../../evals/tasks/refactor-interface) | refactor | 0/1 | 0/1 | 0/1 | 0/1 |
| [refactor-order-total](../../evals/tasks/refactor-order-total) | refactor | 0/1 | 1/1 | 0/1 | 1/1 |
| [tests-order-service](../../evals/tasks/tests-order-service) | tests | 0/1 | 1/1 | 0/1 | 0/1 |
| [winforms-delete-button](../../evals/tasks/winforms-delete-button) | winforms | 0/1 | 0/1 | 1/1 | 0/1 |
| [winforms-grid-look](../../evals/tasks/winforms-grid-look) | winforms | 0/1 | 0/1 | - | 1/1 |
| [winforms-new-form](../../evals/tasks/winforms-new-form) | winforms | 0/1 | 0/1 | 0/1 | 0/1 |
| [winforms-refresh-thread](../../evals/tasks/winforms-refresh-thread) | winforms | 0/1 | 1/1 | - | 1/1 |
| [winforms-resize](../../evals/tasks/winforms-resize) | winforms | - | 0/1 | - | 0/1 |
| [wpf-bugfix-resource](../../evals/tasks/wpf-bugfix-resource) | wpf | - | 1/1 | 1/1 | 1/1 |
| [wpf-bugfix-total](../../evals/tasks/wpf-bugfix-total) | wpf | - | 1/1 | - | 0/1 |
| [wpf-button-style](../../evals/tasks/wpf-button-style) | wpf | - | 0/1 | - | 0/1 |
| [wpf-delete-order](../../evals/tasks/wpf-delete-order) | wpf | - | 1/1 | - | 1/1 |
| [wpf-empty-message](../../evals/tasks/wpf-empty-message) | wpf | - | 0/1 | - | 0/1 |
| [wpf-layout-resize](../../evals/tasks/wpf-layout-resize) | wpf | - | 1/1 | - | 1/1 |
| [wpf-quantity-check](../../evals/tasks/wpf-quantity-check) | wpf | - | 0/1 | - | - |
| [wpf-search-box](../../evals/tasks/wpf-search-box) | wpf | - | 0/1 | - | 0/1 |
| [wpf-unsaved-bold](../../evals/tasks/wpf-unsaved-bold) | wpf | - | 0/1 | - | 1/1 |
| [wpf-user-control](../../evals/tasks/wpf-user-control) | wpf | - | 0/1 | - | - |

## r21에서 실패한 실행

| 과제 | 채점에서 걸린 것 | 원인 | 조치 |
|---|---|---|---|
| depot-bugfix-due-date | test: 1 failed: HiddenDueDateTests.The_due_date_of_the_order_that_is_left_counts | 남은 청구서를 거르는 조건을 엉뚱하게 씀(`CREDIT-`로 결제된 것만 남김) | 아직 없음 |
| feature-business-days | test: Tests FAILED: MSBuild Shop.sln + vstest.console (8.1s). Exit code -1073741571. Last lines of the output: \| Microsoft (R) Test Execution Command Line Tool Version 17.8.0 (x64) | 쉬는 날에 0일을 더하면 자기 자신을 끝없이 부르고, 음수 날짜를 앞으로 셈 | 다음 후보: 새로 만든 코드를 부르는 테스트 없이는 끝내지 못하게 함 |
| feature-csv-export | test: 1 failed: HiddenOrderCsvTests.Special_characters_are_quoted | 안쪽 따옴표만 바꾸고 값 전체를 따옴표로 감싸지 않음. 고치라는 안내를 두 번 받고도 그대로 끝냄 | 다음 후보: 위와 같음 |
| refactor-interface | test: Tests did not run because the build failed. \| Build FAILED: MSBuild Shop.sln + vstest.console (6.3s). 2 errors, 0 warnings. | 인터페이스 파일만 만들고 "Inventory와 OrderService도 고쳤고 테스트가 통과한다"고 답함 | 다음 후보: 고쳤다고 한 파일이 실제로 바뀌었는지 대조함 |
| tests-order-service | testFails customer-first: the tests still pass when the code is broken this way | "바뀌지 않아야 한다"고 주석만 쓰고 `TotalSpent`를 확인하지 않음 | 다음 후보: 요청에 나온 값을 확인하는지 살핌 |
| winforms-new-form | the agent did not finish within 15 minutes (and 3.1 more for the time the server did not answer)<br>src/Desk.WinForms/OrderForm.Designer.cs is missing | 같은 자리를 되풀이해 고치다 처음부터 다시 시작했고 시간이 다 됨 | 겹친 다른 하나의 위치를 알려 줌 (`0585235`, 이 라운드 빌드에는 없음) |
| winforms-resize | test: 1 failed: HiddenResizeTests.The_grid_grows_and_the_rest_stays_at_the_edges | 상태 글자를 왼쪽이 아니라 오른쪽 가장자리에 붙임 | 아직 없음 |
| wpf-button-style | test: 1 failed: HiddenButtonStyleTests.The_buttons_are_equally_large_with_equal_gaps | 스타일의 `Margin`이 8이라 버튼 사이가 8이 아니라 16으로 벌어짐 | 아직 없음 |
| wpf-empty-message | test: 1 failed: HiddenEmptyMessageTests.The_message_shows_only_without_orders | 안내 문구를 `Collapsed`로만 넣고, 주문이 없을 때 보이게 하는 코드가 없음 | 아직 없음 |
| wpf-search-box | the agent did not finish within 15 minutes (and 8 more for the time the server did not answer)<br>test: 3 failed: HiddenSearchTests.Changes_of_orders_that_are_not_shown_are_saved_too, MainWindowTests.Shows_the_orders_and_their_total, HiddenSearchTests.Typing_filters_the_list_at_once | 뷰모델에 없는 `OrdersViewSource`를 화면에 연결하고 못 고침. 서버 무응답 8분 포함 | 아직 없음 |
| wpf-user-control | 제외: 모델 서버가 응답하지 않음 | - | - |
| feature-cancel-order | test: 1 failed: HiddenCancelTests.Cancelling_a_paid_order_puts_the_items_back | 재고를 되돌리려고 `Remove`에 음수를 넘겼는데, 이 메서드는 0 이하를 거절함 | 다음 후보: 부르는 메서드가 거절하는 값을 알려 줌 |
| feature-stock-import | test: 2 failed: HiddenStockImportTests.Reports_the_bad_lines_and_goes_on, HiddenStockImportTests.Adds_the_good_lines | 세미콜론으로 나눈 제품 이름의 앞뒤 공백을 지우지 않음. 고치라는 안내를 세 번 받고도 그대로 끝냄 | 다음 후보: 위와 같음 |
| winforms-delete-button | test: 3 failed: HiddenDeleteButtonTests.Does_nothing_without_orders, HiddenDeleteButtonTests.Stands_left_of_refresh_without_covering_anything, HiddenDeleteButtonTests.Deletes_the_selected_order | 디자이너 파일에서 새 버튼의 `Name`, `Text`, `Size`를 빠뜨림 | 다음 후보: 빠진 속성을 바로 알려 줌 |
| wpf-bugfix-total | test: 1 failed: HiddenTotalTests.The_total_follows_the_quantities | 합계를 같은 뜻의 반복문으로 바꾸기만 하고, 수량이 바뀔 때 화면에 알리지 않음 | 아직 없음 |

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
| winforms-new-form | the agent did not finish within 15 minutes (and 7.4 more for the time the server did not answer)<br>src/Desk.WinForms/OrderForm.Designer.cs is missing | `OrderForm.cs`에 빈 `InitializeComponent()`를 두고 디자이너 파일에 또 만들어, 겹친 자리를 못 찾고 시간이 다 됨 | 겹친 다른 하나의 위치를 알려 줌 (PR 251의 0585235, r21 빌드에는 없음) |
| winforms-refresh-thread | 제외: 모델 서버가 응답하지 않음 | - | - |
| winforms-resize | 제외: 모델 서버가 응답하지 않음 | - | - |

## 단위 테스트

모델 없이 도는 전체 테스트입니다(.NET Framework 4.8). 실패가 하나라도 있으면 코드를 올리지 않습니다.

| 커밋 | PR | 통과 | 실패 |
|---|---|---|---|
| `03512a5` | [261](https://github.com/imagineiluv/NexaCoder/pull/261) | 1,485 | 0 |
| `dfbd255` | [260](https://github.com/imagineiluv/NexaCoder/pull/260) | 1,463 | 0 |
| `6721c82` | [259](https://github.com/imagineiluv/NexaCoder/pull/259) | 1,481 | 0 |
| `cf1ad09` | [258](https://github.com/imagineiluv/NexaCoder/pull/258) | 1,450 | 0 |
| `650f639` | [257](https://github.com/imagineiluv/NexaCoder/pull/257) | 1,438 | 0 |
| `271b678` | [256](https://github.com/imagineiluv/NexaCoder/pull/256) | 1,433 | 0 |
| `f766979` | [255](https://github.com/imagineiluv/NexaCoder/pull/255) | 1,430 | 0 |
| `7bcae6c` | [254](https://github.com/imagineiluv/NexaCoder/pull/254) | 1,423 | 0 |
| `552d913` | [253](https://github.com/imagineiluv/NexaCoder/pull/253) | 1,382 | 0 |
| `29b40ad` | [252](https://github.com/imagineiluv/NexaCoder/pull/252) | 1,332 | 0 |
| `0585235` | [251](https://github.com/imagineiluv/NexaCoder/pull/251) | 2,746 | 0 |
| `7883c56` | [251](https://github.com/imagineiluv/NexaCoder/pull/251) | 2,739 | 0 |
| `0de22c7` | [251](https://github.com/imagineiluv/NexaCoder/pull/251) | 2,730 | 0 |
| `61693f5` | [251](https://github.com/imagineiluv/NexaCoder/pull/251) | 2,726 | 0 |
| `34b0b96` | [251](https://github.com/imagineiluv/NexaCoder/pull/251) | 2,635 | 0 |
| `0739f75` | [249](https://github.com/imagineiluv/NexaCoder/pull/249) | 2,532 | 0 |

## 실행별 자료

실행 하나하나의 단계 수, 시간, 토큰, 도구 오류, 걸린 검사는 [runs.csv](runs.csv)에 있습니다. 원본 로그는 서버 주소와 PC 경로가 들어 있어 올리지 않습니다.
