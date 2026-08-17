# Agent 365 관찰성 게이트웨이 — .NET 구현

이 디렉터리는 관광 에이전트의 Microsoft Purview DLP 검사와 Agent 365
관찰성 내보내기를 담당하는 .NET 10 게이트웨이입니다. ASP.NET Core로 HTTP
요청을 받고, Microsoft Graph 정책 결과와 Agent 365 OpenTelemetry span을
동일한 프로세스에서 처리합니다.

`../obs_gateway_python/` 및 `../obs_gateway_nodejs/` 구현과 같은 JSON, 환경 변수,
HTTP 응답 계약을 사용합니다. 에이전트 코드를 변경하지 않고 구현을 교체할 수
있지만, 동일한 호스트와 포트에서는 게이트웨이 하나만 실행해야 합니다.

## 제공하는 API

| 메서드 | 경로 | 역할 | 정상 응답 |
|---|---|---|---:|
| `GET` | `/health` | 서버 상태와 DLP 활성화 여부 확인 | `200` |
| `POST` | `/v1/dlp/evaluate` | 프롬프트 또는 모델 응답의 정책 평가 | `200` |
| `POST` | `/v1/telemetry` | 텔레메트리 검증 및 Agent 365 내보내기 | `202` |

`PURVIEW_DLP_FAIL_CLOSED=true`인 상태에서 인증, 네트워크, Graph 또는 응답
검증 오류가 발생하면 DLP 엔드포인트는 HTTP 502와 `blocked: true`를
반환합니다.

## 처리 흐름

```text
HTTP 요청
  │
  ├─ API 키, Content-Type, 본문 크기 및 JSON 계약 검증
  │
  ├─ /v1/dlp/evaluate
  │    ├─ 사용자별 보호 범위 캐시 조회
  │    ├─ Microsoft Graph에서 보호 범위 계산
  │    ├─ 콘텐츠 정책 평가
  │    └─ allow/block 결정 반환
  │
  └─ /v1/telemetry
       ├─ 추론 이벤트 검증
       ├─ invoke_agent 및 chat span 생성
       └─ Agent 365로 내보내고 flush
```

## 프로젝트 구조

```text
obs_gateway_dotnet/
├── ObsGateway.slnx
├── src/
│   └── ObsGateway/
│       ├── ObsGateway.csproj          .NET 10 웹 프로젝트와 NuGet 의존성
│       ├── Program.cs                 설정, 의존성, HTTP 서버 수명 주기 조립
│       ├── Config.cs                  .env 로딩과 타입/범위 검증
│       ├── Auth/
│       │   └── AgentTokenProvider.cs  Agentic 토큰 교환과 토큰 캐시
│       ├── Http/                      라우팅, 인증, JSON 요청/응답 계약
│       ├── Purview/                   DLP 타입, 정책 서비스, Graph 클라이언트
│       ├── Telemetry/
│       │   ├── TelemetryEvent.cs      텔레메트리 계약 검증
│       │   └── Agent365TelemetryExporter.cs
│       │                              Agent 365 span 구성 및 내보내기
│       └── Shared/                    공통 오류와 보조 타입
│
├── tests/
│   └── ObsGateway.Tests/              xUnit 단위 및 HTTP 계약 테스트
├── .env                               실제 로컬 설정(커밋 금지)
├── .env.example                       전체 설정 키와 설명이 있는 템플릿
└── README.md
```

Python과 TypeScript 구현도 같은 기능 경계를 사용합니다. 처음 코드를 읽을
때는 `Program.cs`, `Http/`, `Purview/`, `Telemetry/`, `Auth/` 순서로 보면 요청이
어떻게 구성되고 외부 서비스로 전달되는지 쉽게 따라갈 수 있습니다.

## 요구 사항

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Agent 365에서 프로비저닝한 연결 설정
- 필요한 Microsoft Graph 애플리케이션 권한과 관리자 동의
- 애플리케이션 위치와 SIT 규칙이 구성된 Microsoft Purview DLP 정책

설치된 SDK를 확인합니다.

```bash
dotnet --version
```

출력의 주 버전이 `10`이어야 합니다.

## 복원과 빌드

```bash
cd obs_gateway_dotnet
dotnet restore
dotnet build
```

운영 배포에 가까운 Release 빌드는 다음과 같이 확인할 수 있습니다.

```bash
dotnet build -c Release
```

## 환경 변수 설정

```bash
cd obs_gateway_dotnet
cp .env.example .env
```

게이트웨이는 시작할 때 이 디렉터리의 `.env`를 읽습니다. 이미 프로세스 환경에
설정된 값은 그대로 유지되므로 배포 환경에서는 비밀 관리 시스템이나 컨테이너
환경 변수를 사용할 수 있습니다.

다른 위치의 파일을 사용해야 하면 `.env` 안이 아니라 프로세스 환경에 절대
경로를 지정합니다.

```bash
OBS_GATEWAY_ENV_FILE=/path/to/gateway.env \
  dotnet run --project src/ObsGateway
```

주요 설정 그룹:

- HTTP 서버: `OBS_GATEWAY_*`
- Purview DLP: `PURVIEW_*`
- Agent 365 span 및 exporter: `ENABLE_A365_*`, `A365_*`
- Agent 365 연결: `CONNECTIONS__SERVICE_CONNECTION__*`
- 에이전트 메타데이터: `AGENT365OBSERVABILITY__*`

`PURVIEW_APPLICATION_ID`를 비워 두면 `AGENT_ID`를 사용합니다. 이 ID는
Purview DLP 정책의 애플리케이션 위치와 일치해야 합니다.

`OBS_GATEWAY_API_KEY`를 설정하면 두 POST 엔드포인트에 정확히 같은 bearer
secret이 필요합니다. `agent_python/.env`의 `OBS_GATEWAY_API_KEY`에도 같은
값을 설정하십시오. 실제 클라이언트 비밀과 API 키는 `.env.example`이나 Git에
커밋하지 마십시오.

기본 loopback 주소가 아닌 인터페이스에 바인딩할 때는 API 키만으로 전송 구간이
암호화되지 않습니다. 반드시 HTTPS reverse proxy 또는 동등한 TLS 경계 뒤에서
게이트웨이를 운영하십시오.

## 실행

```bash
cd obs_gateway_dotnet
dotnet run --project src/ObsGateway
```

정상적으로 시작되면 기본적으로 다음 주소를 사용합니다.

```text
http://127.0.0.1:4318
```

다른 터미널에서 상태를 확인합니다.

```bash
curl http://127.0.0.1:4318/health
```

예상 응답:

```json
{"status":"ok","purview_dlp_enabled":true}
```

종료하려면 실행 중인 터미널에서 `Ctrl+C`를 누릅니다. 게이트웨이는 새 요청
수신을 중단하고 진행 중인 요청과 telemetry exporter 종료를 기다립니다.

## DLP 평가 세부 흐름

1. 사용자별 보호 범위를 캐시에서 조회합니다.
2. 캐시가 없거나 만료되면 Graph의 `protectionScopes/compute`를 호출합니다.
3. 보호 범위 자체에 block 동작이 있으면 민감 콘텐츠를 추가 전송하지 않고
   즉시 차단합니다.
4. 활동이 범위에 포함되면 Graph의 `processContent`를 호출합니다.
5. Graph가 `protectionScopeState: modified`를 반환하면 보호 범위를 한 번
   갱신하고 다시 평가합니다.
6. `restrictAccess/block` 동작이 있으면 `allowed: false`를 반환합니다.

동일 사용자에 대한 보호 범위 요청이 이미 진행 중이면 다른 요청은 같은 비동기
작업을 공유하여 중복 Graph 호출을 줄입니다.

## 타임아웃과 fail-closed

`PURVIEW_TIMEOUT_SECONDS`는 Graph 요청 하나에 적용됩니다. 전체 DLP 평가는
보호 범위 계산과 콘텐츠 처리 등 여러 Graph 요청을 포함할 수 있습니다.

```dotenv
# obs_gateway_dotnet/.env
PURVIEW_TIMEOUT_SECONDS=20

# ../agent_python/.env
OBS_GATEWAY_TIMEOUT_SECONDS=60
```

`PURVIEW_DLP_FAIL_CLOSED=true`이면 다음 실패는 HTTP 502와 차단 결과를
발생시킵니다.

- 토큰 발급 실패
- Graph 네트워크 연결 실패
- Graph 요청 타임아웃
- Graph HTTP 오류
- 예상하지 못한 Graph 응답

이는 DLP 서비스를 사용할 수 없을 때 민감 콘텐츠가 우회되는 것을 막기 위한
의도적인 보안 동작입니다.

## 관찰성 이벤트

`POST /v1/telemetry`는 에이전트의 JSON을 검증한 뒤 다음 두 span을 만듭니다.

- 바깥쪽 `invoke_agent`: 전체 에이전트 요청과 응답
- 안쪽 `chat`: Azure OpenAI 추론

이벤트에는 현재 사용자 입력과 해당 응답, 토큰 수, 종료 사유, 호출자 정보,
세션 및 대화 ID가 포함됩니다. 시스템 프롬프트와 전체 이전 대화 기록은
게이트웨이로 전송하지 않습니다.

`A365_OBSERVABILITY_CONSOLE=true`는 디버깅에 유용하지만 콘솔에 프롬프트와
응답 내용이 나타날 수 있으므로 운영 환경에서는 주의해서 사용하십시오.

## 테스트

```bash
cd obs_gateway_dotnet
dotnet test
```

전체 권장 검증 순서:

```bash
dotnet restore
dotnet build
dotnet test
dotnet build -c Release
```

단위 테스트는 가짜 Graph 및 telemetry 의존성을 사용하므로 Azure 자격 증명이
필요하지 않고 실제 Purview 정책을 수정하지 않습니다.

## 실제 연동 확인

게이트웨이를 실행한 뒤 저장소 루트에서 DLP 전용 SIT 테스트를 수행할 수
있습니다.

```bash
agent_python/.venv/bin/python agent_python/agent.py --sit
```

Azure OpenAI와 텔레메트리까지 포함하려면 다음을 사용합니다.

```bash
agent_python/.venv/bin/python agent_python/agent.py --sit --ai
```

`--ai`는 실제 모델 호출과 비용을 발생시킬 수 있습니다.

## 문제 해결

### 주소가 이미 사용 중임

포트 4318을 다른 게이트웨이가 사용 중인지 확인하십시오. Python, TypeScript,
.NET 구현 중 하나만 실행하거나 게이트웨이 포트와 `agent_python/.env`의 두 URL을
함께 변경하십시오.

### `Configuration error`

오류 메시지에 표시된 키를 `.env.example`과 비교하십시오. 빈 값이 허용되지
않는 Agent 365 메타데이터와 연결 설정이 있습니다. `.env`가
`obs_gateway_dotnet/`에 있는지도 확인하십시오.

### HTTP 502

fail-closed 설정에서 Purview 평가를 안전하게 완료하지 못했다는 뜻입니다.
로그의 요청 ID와 오류 유형을 이용해 다음을 점검하십시오.

- Graph 애플리케이션 권한과 관리자 동의
- Agent 365 연결 및 테넌트 ID
- 네트워크와 프록시
- Purview 애플리케이션 위치
- Graph 요청 타임아웃

### 예상한 민감 정보가 허용됨

게이트웨이가 SIT를 직접 판별하는 것은 아닙니다. Purview 정책의 대상
애플리케이션, 규칙 모드, SIT, 최소 개수 및 신뢰도 설정을 확인하십시오.
