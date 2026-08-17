# Agent 365 관찰성 게이트웨이 — Python 구현

이 디렉터리는 관광 에이전트와 Microsoft 서비스 사이에서 동작하는 Python
게이트웨이입니다. 에이전트가 보낸 JSON을 검증하고, Microsoft Purview DLP
정책을 평가하며, 완료된 모델 호출을 Agent 365 OpenTelemetry span으로
변환합니다.

`../obs_gateway_nodejs/`의 TypeScript 구현과 같은 환경 변수와 HTTP 계약을
사용합니다. 두 구현 중 하나만 실행하십시오.

## 제공하는 API

| 메서드 | 경로 | 역할 | 정상 응답 |
|---|---|---|---:|
| `GET` | `/health` | 서버 상태 및 DLP 활성화 여부 확인 | `200` |
| `POST` | `/v1/dlp/evaluate` | `uploadText` 또는 `downloadText` 정책 평가 | `200` |
| `POST` | `/v1/telemetry` | 추론 이벤트 검증 및 Agent 365 내보내기 | `202` |

DLP 평가를 안전하게 완료할 수 없고 `PURVIEW_DLP_FAIL_CLOSED=true`이면
게이트웨이는 HTTP 502와 `blocked: true`를 반환합니다.

## 내부 처리 흐름

```text
HTTP 요청
  │
  ├─ 인증 헤더와 JSON 크기/형식 검증
  ├─ 요청 계약을 Python dataclass로 변환
  │
  ├─ /v1/dlp/evaluate
  │    ├─ 사용자 보호 범위 캐시 조회
  │    ├─ 필요 시 Microsoft Graph에서 범위 계산
  │    ├─ 콘텐츠 정책 평가
  │    └─ allow/block 결정 반환
  │
  └─ /v1/telemetry
       ├─ 텔레메트리 이벤트 검증
       ├─ invoke_agent 및 chat span 생성
       └─ Agent 365로 내보낸 후 flush
```

## 프로젝트 구조

```text
obs_gateway/
├── src/obs_gateway/
│   ├── __init__.py
│   ├── __main__.py                 설정과 의존성을 조립하고 서버 실행
│   ├── config.py                   .env 로딩 및 타입/범위 검증
│   │
│   ├── auth/
│   │   └── token_provider.py       Agentic 토큰 교환과 토큰 캐시
│   │
│   ├── http/
│   │   ├── server.py               라우팅, 상태 코드, 요청 ID, 로깅
│   │   ├── request.py              API 키와 JSON 요청 본문 검증
│   │   └── response.py             일관된 JSON 응답 작성
│   │
│   ├── purview/
│   │   ├── types.py                DLP 입력/결정/보호 범위 dataclass
│   │   ├── dlp_service.py          정책 평가와 thread-safe 범위 캐시
│   │   └── graph_client.py         인증된 Microsoft Graph JSON 전송
│   │
│   ├── telemetry/
│   │   ├── event.py                에이전트 텔레메트리 계약 검증
│   │   └── exporter.py             Agent 365 span 구성 및 내보내기
│   │
│   └── shared/
│       └── errors.py               설정, 검증, Graph 오류 타입
│
├── tests/                           단위 및 HTTP 계약 테스트
├── pyproject.toml                   설치 가능한 Python 패키지 정의
├── server.py                        이전 실행 방식을 위한 호환 런처
├── .env                             실제 로컬 설정(커밋 금지)
└── .env.example                     전체 설정 키와 설명이 있는 템플릿
```

처음 코드를 읽는다면 다음 순서를 권장합니다.

1. `src/obs_gateway/__main__.py`에서 객체가 어떻게 조립되는지 확인합니다.
2. `http/server.py`에서 각 HTTP 경로가 어떤 서비스로 연결되는지 확인합니다.
3. DLP 동작은 `purview/dlp_service.py`를 읽습니다.
4. 실제 Graph 통신은 `purview/graph_client.py`에서 확인합니다.
5. 관찰성 span은 `telemetry/exporter.py`에서 확인합니다.

## 설치

저장소 루트에서 실행하는 경우:

```bash
python3 -m venv obs_gateway/.venv
obs_gateway/.venv/bin/python -m pip install -e obs_gateway
```

또는 이 디렉터리로 이동한 뒤 실행할 수 있습니다.

```bash
cd obs_gateway
python3 -m venv .venv
.venv/bin/python -m pip install -e .
```

`-e`는 editable 설치를 뜻합니다. `src/obs_gateway/`의 코드를 수정하면 패키지를
다시 설치하지 않아도 다음 실행에 변경 사항이 반영됩니다.

## 환경 변수 설정

```bash
cd obs_gateway
cp .env.example .env
```

`.env.example`에는 현재 지원하는 모든 키가 실제 할당 형식으로 포함되어
있습니다. 주석을 읽고 빈 값을 채우십시오. 특히 다음 그룹이 중요합니다.

### HTTP 서버

- `OBS_GATEWAY_HOST`: 기본값 `127.0.0.1`
- `OBS_GATEWAY_PORT`: 기본값 `4318`
- `OBS_GATEWAY_MAX_REQUEST_BYTES`: 요청 본문 크기 제한
- `OBS_GATEWAY_API_KEY`: 원격 노출 시 사용하는 선택적 bearer secret

### Purview DLP

- `PURVIEW_DLP_ENABLED`: DLP 평가 활성화 여부
- `PURVIEW_DLP_FAIL_CLOSED`: Graph 오류 시 차단 여부
- `PURVIEW_APPLICATION_ID`: Purview 정책이 대상으로 삼는 애플리케이션 ID
- `PURVIEW_TIMEOUT_SECONDS`: Graph 요청 하나의 제한 시간
- `PURVIEW_SCOPE_CACHE_SECONDS`: 사용자 보호 범위 캐시 시간

### Agent 365 인증 및 관찰성

- `CONNECTIONS__SERVICE_CONNECTION__SETTINGS__*`: Agent 365 연결 자격 증명
- `AGENT_ID`: 등록된 Agent 365 애플리케이션 ID
- `AGENT365OBSERVABILITY__*`: span에 기록할 에이전트 메타데이터
- `ENABLE_A365_OBSERVABILITY_EXPORTER`: 원격 내보내기 활성화 여부

클라이언트 비밀과 실제 액세스 정보는 Git에 커밋하지 마십시오.

## 실행

```bash
cd obs_gateway
.venv/bin/python -m obs_gateway
```

호환 런처도 사용할 수 있습니다.

```bash
.venv/bin/python server.py
```

정상 시작 메시지:

```text
Agent 365 observability gateway listening on http://127.0.0.1:4318
Purview DLP enabled: True
DLP endpoint: POST /v1/dlp/evaluate
Telemetry endpoint: POST /v1/telemetry
```

상태 확인:

```bash
curl http://127.0.0.1:4318/health
```

종료하려면 실행 중인 터미널에서 `Ctrl+C`를 누릅니다.

## DLP 서비스의 주요 설계

### 보호 범위 캐시

Purview 보호 범위는 사용자별로 캐시됩니다. 같은 사용자에 대한 여러 HTTP
요청이 동시에 캐시 miss를 만나더라도 첫 번째 스레드만 Graph를 호출하고,
나머지 스레드는 같은 `Future` 결과를 기다립니다. 네트워크 요청 중에는 전역
lock을 잡지 않으므로 다른 사용자의 요청을 불필요하게 막지 않습니다.

### 정책 변경 처리

`processContent`가 `protectionScopeState: modified`를 반환하면 캐시된 보호
범위를 한 번 새로 계산하고 콘텐츠를 다시 평가합니다. 무한 재시도는 하지
않습니다.

### Fail closed

다음 오류는 `PURVIEW_DLP_FAIL_CLOSED=true`일 때 모두 차단으로 처리됩니다.

- Agent 365 또는 Graph 토큰 발급 실패
- 네트워크 연결 실패
- Graph 요청 타임아웃
- Graph HTTP 오류
- 예상하지 못한 JSON 응답

오류 응답에는 내부 토큰이나 콘텐츠를 노출하지 않으며 로그에는 요청 ID를
남겨 추적할 수 있게 합니다.

## 타임아웃 설정

`PURVIEW_TIMEOUT_SECONDS`는 Graph 요청 하나에 적용됩니다. 보호 범위를 처음
계산하는 요청이나 정책 갱신 요청은 여러 Graph 호출을 수행할 수 있습니다.

권장 예시:

```dotenv
# obs_gateway/.env
PURVIEW_TIMEOUT_SECONDS=20

# ../agent/.env
OBS_GATEWAY_TIMEOUT_SECONDS=60
```

에이전트 제한 시간이 더 짧으면 게이트웨이가 Graph 응답을 기다리는 중에
에이전트가 먼저 `TimeoutError`를 발생시킬 수 있습니다.

## 테스트

```bash
cd obs_gateway
.venv/bin/python -m unittest discover -s tests -v
```

테스트 범위에는 다음이 포함됩니다.

- 환경 변수 타입과 기본값 검증
- 텔레메트리 JSON 계약 검증
- Graph 타임아웃과 잘못된 응답 분류
- 보호 범위 캐시 재사용
- 동시 보호 범위 요청 공유
- 정책 변경 시 한 번의 새로 고침
- fail-open 및 fail-closed 동작
- API 키, DLP, 텔레메트리 HTTP 계약

테스트는 가짜 Graph 전송 계층과 가짜 exporter를 사용하므로 Azure 자격 증명이
필요하지 않고 실제 Purview 정책을 변경하지 않습니다.

## 운영 확인

실제 Purview 연결만 확인하려면 저장소 루트에서 DLP 전용 SIT 테스트를
실행합니다.

```bash
agent/.venv/bin/python agent/agent.py --sit
```

Azure OpenAI와 텔레메트리까지 확인하려면 `--ai`를 추가할 수 있지만 실제 모델
호출과 비용이 발생할 수 있습니다.

## 문제 해결

### `Address already in use`

포트 4318을 다른 프로세스가 사용하고 있습니다. TypeScript 게이트웨이가 이미
실행 중인지 확인하고 하나만 실행하십시오.

### HTTP 502와 `activity blocked`

fail-closed 설정에 따른 안전한 동작입니다. 로그의 `request_id`와 구체적인
Graph 오류를 확인하고 권한, 관리자 동의, 네트워크, 정책 위치를 점검하십시오.

### `Configuration error`

게이트웨이는 SDK를 초기화하기 전에 `.env` 전체를 검증합니다. 오류 메시지에
표시된 키를 `.env.example`의 설명과 비교하십시오. 빈 값이 허용되지 않는 필수
키도 있습니다.

### SIT 예상값과 실제 정책 결과가 다름

게이트웨이는 SIT를 로컬에서 판별하지 않습니다. Microsoft Purview 테넌트
정책의 애플리케이션 위치, 규칙, SIT, 최소 개수 및 신뢰도 조건을 확인하십시오.
