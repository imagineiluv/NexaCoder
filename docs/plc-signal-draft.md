# Excel과 PDF에서 PLC 요청·응답 초안 만들기

로컬 TestBench MCP에 연결하고 워크플로우 열기에서 프로젝트의 PLCDriver MAP XML을 선택합니다. **Excel / PDF → PLC draft**에서 .xlsx 또는 .pdf 파일을 선택합니다. 선택한 파일의 표시된 시트를 모두 읽습니다. 숨긴 시트는 제외합니다.

PDF는 페이지마다 첫 줄에 아래 열 이름을 넣고 이후 한 줄에 신호 하나를 배치합니다. 공백으로 열을 구분하며 값 안의 공백은 지원하지 않습니다. 한 파일에 최대 64페이지까지 가로 방향 텍스트를 읽습니다. 행 번호는 페이지에서 추출된 텍스트 순서입니다. 스캔 이미지만 있거나 텍스트가 숨겨진 페이지, 누락된 열이 있으면 해당 페이지를 확인하고 검토한 내용을 표로 변환합니다. 이미지 속 글자는 자동 인식하지 않습니다.

각 시트의 A1에 다음 탭 구분 표를 붙여 넣습니다. 첫 행의 이름과 순서를 유지하고, 원본 신호에 맞게 두 행을 수정합니다.

```tsv
device	signal	address	width	type	unit	protocol	role	port	relation	value
PLC1	REQ.START	M100	1	BIT	bool	mc3e	listen	5001	trigger	1
PLC1	STATUS.READY	M200	1	BIT	bool	mc3e	listen	5001	reply	1
```

- 한 장치에서 클라이언트가 요청 비트를 1로 쓸 때 PLC가 응답 비트를 쓰는 흐름을 지원합니다. 초기값이 이미 기대값과 같으면 응답 여부를 판단하기 어려우므로 초기 상태와 실행 이력도 확인하세요.
- 프로젝트 MAP의 블록명과 항목명, 주소를 대조합니다. MC3E 비트 주소는 M, SM, L은 10진수이고 B, X, Y는 16진수입니다. 수식과 병합 셀은 검토 후 값으로 정리합니다.
- 파일은 최대 8개, 각 4 MiB, 신호 행은 전체 128개까지입니다. 중복 신호는 한 번만 생성하며 출처는 보존합니다. 충돌하면 시트와 셀 범위 또는 PDF 페이지와 행 번호를 확인합니다. 제외할 행을 해제하고 **Revalidate selected rows**를 누르면 선택한 행을 MAP과 다시 대조합니다. 제외한 행은 내보내기 폴더의 `excluded-evidence.json`에 별도로 보존합니다.
- **Approve and export**로 새 폴더를 선택합니다. 검토한 원본과 MAP이 달라지면 다시 미리 봐야 합니다. 내보낸 폴더에는 원문 행과 MAP 사본도 포함되므로 공유 범위를 확인하세요.

TestBench에서 `scenario.json`을 열거나 NexaEmulator에서 `emulator.yaml`을 엽니다. 두 실행기는 같은 흐름을 서로 다른 역할로 표현합니다. TestBench는 단일 전이를 관찰하고 에뮬레이터는 요청을 받아 응답합니다. 내보내기 자체는 통신을 시작하지 않습니다.

에뮬레이터 콘솔이 PATH에 있으면 내보낸 폴더에서 다음 명령으로 확인할 수 있습니다.

```powershell
NexaEmulator.Console.exe emulator.yaml --check
NexaEmulator.Console.exe emulator.yaml --expect reply.expect.yaml --free-ports
```

## 비정형 문서에서 AI로 신호 후보 추출하기

MAP을 열고 **AI extract signals**를 눌러 TXT, MD, XLSX, 텍스트 PDF 중 한 파일을 선택합니다. Excel은 표시된 시트의 A열부터 BL열까지 읽습니다. 수식이나 오류 셀이 있으면 값을 확인한 뒤 다시 시도합니다. PDF 이미지는 문자 인식하지 않습니다. 문서는 최대 4 MiB, 추출된 텍스트는 최대 400행, 한 행 512자, 합계 24,000자까지 지원합니다.

다음은 한 장치의 입력 예입니다.

```text
Device PLC1 mc3e listen port 5001 width 1 BIT unit bool
Request REQ.START M100 = 1
Response STATUS.READY M200 = 1
```

1. 전송할 텍스트와 모델 주소를 확인합니다. 전송 버튼을 누르면 표시된 행을 설정된 모델에 전달합니다. 이 요청에 별도의 MAP 파일이나 문서 경로는 첨부하지 않습니다.
2. 제안된 각 항목의 해석값과 인용된 원문을 대조합니다. 신호명과 주소가 한 줄에서 함께 확인되지 않으면 주소가 미확정으로 남습니다. 원문에 수치가 등장해도 그 수치가 폭인지 기대값인지는 직접 확인하세요. 모델이 누락한 행도 원본에서 확인합니다.
3. 확인한 행만 선택하고 **Revalidate selected rows**를 누릅니다. 요청과 응답이 모두 있어야 합니다. 누락된 값이나 잘못된 해석은 원문에 명확히 적거나 지정된 Excel 양식에 옮겨 다시 검사합니다.
4. 새 폴더에 내보내기 전에 검증된 초안과 제외할 행을 확인합니다. 분석 후 원본이 바뀌면 다시 분석합니다.
