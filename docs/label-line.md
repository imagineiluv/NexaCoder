# 라벨 공정 모니터

설비 배치, 인쇄 이미지, 판독값과 통신 기록은 .NET Framework 4.8용 NexaTestBench의 공정 모니터에서 확인한다. 기본 라벨 샘플과 선택한 통합 라벨 프로필은 루프백 전용이다.

NexaCoder는 기존 시나리오 편집과 AI 분석, MCP 시험 요청과 결과 조회를 담당한다. 통합 라벨 시나리오에서 TestBench 자동 검사를 켠 뒤 Label coverage를 연다. MCP 시험에는 로컬 실행 허용과 별도 확인이 필요하다. 정상 판독, 재접속, 오판독 및 센서 재시도는 각각 독립 세션으로 동작한다. TestBench 데스크톱에 이미 열린 시험을 제어하지 않는다.

저장된 기존 NexaCoder 배치 파일은 삭제하지 않는다. 새 TestBench 배치는 TestBench 데이터 폴더에 별도 저장된다.
