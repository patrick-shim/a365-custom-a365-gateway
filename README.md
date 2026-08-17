# Agent 365 관찰성 및 Microsoft Purview DLP 관광 에이전트

이 저장소는 Azure OpenAI 기반 관광 에이전트에 다음 두 가지 기능을
추가하는 예제 프로젝트입니다.

1. **Agent 365 관찰성(Observability)**: 모델 호출의 입력, 출력, 토큰 수,
   종료 사유, 사용자 및 대화 식별자를 OpenTelemetry span으로 내보냅니다.
2. **Microsoft Purview DLP**: 사용자 프롬프트와 모델 응답을 Microsoft Graph의
   Purview API로 검사하고, 테넌트 정책이 요구하면 해당 활동을 차단합니다.

에이전트와 게이트웨이는 서로 다른 프로세스로 실행됩니다. 게이트웨이는
Python, TypeScript, .NET 10 세 구현을 제공하며, 세 구현은 같은 HTTP API와
환경 변수 계약을 사용합니다. **한 번에 게이트웨이 하나만 실행해야 합니다.**

## 전체 동작 구조

```text
사용자
  │
  ▼
agent_python/agent.py
  │
  ├─ 1. 프롬프트 DLP 검사 ──────────────┐
  │                                  │
  │                                  ▼
  │                         Python, TypeScript 또는 .NET 게이트웨이
  │                         ├─ Microsoft Graph / Purview DLP
  │                         └─ Agent 365 Observability
  │
  ├─ 2. 허용된 경우 Azure OpenAI 호출
  ├─ 3. 모델 응답 DLP 검사
  └─ 4. 허용된 완료 이벤트를 텔레메트리로 전송
```

프롬프트는 Azure OpenAI 호출 전에 `uploadText` 활동으로 검사됩니다. 모델
응답은 사용자에게 표시되거나 관찰성 데이터로 내보내기 전에 `downloadText`
활동으로 검사됩니다. Purview가 `restrictAccess/block` 동작을 반환하면 해당
방향의 처리는 즉시 중단됩니다.

## 프로젝트 구조

```text
.
├── agent_python/
│   ├── agent.py                 Azure OpenAI 채팅 및 게이트웨이 클라이언트
│   ├── sits.yaml                합성 민감 정보 유형(SIT) 테스트 샘플
│   ├── requirements.txt         에이전트 Python 의존성
│   ├── .env                     로컬 에이전트 설정(커밋 금지)
│   └── .env.example             설명이 포함된 에이전트 설정 템플릿
│
├── obs_gateway_python/          Python 게이트웨이 구현
│   ├── src/obs_gateway/
│   │   ├── __main__.py          애플리케이션 조립 및 프로세스 수명 주기
│   │   ├── config.py            환경 변수 로딩 및 검증
│   │   ├── auth/                Agent 365 및 Graph 토큰 발급
│   │   ├── http/                HTTP 라우팅과 JSON 입출력
│   │   ├── purview/             DLP 정책 처리와 Graph 통신
│   │   ├── telemetry/           이벤트 검증과 span 내보내기
│   │   └── shared/              공통 오류 타입
│   ├── tests/                   Python 단위 및 HTTP 계약 테스트
│   ├── pyproject.toml           패키지 및 의존성 정의
│   └── .env.example             Python 게이트웨이 설정 템플릿
│
├── obs_gateway_nodejs/          TypeScript 게이트웨이 구현
│   ├── src/
│   │   ├── index.ts             애플리케이션 조립 및 프로세스 수명 주기
│   │   ├── config.ts            환경 변수 로딩 및 검증
│   │   ├── auth/                Agent 365 및 Graph 토큰 발급
│   │   ├── http/                HTTP 라우팅과 JSON 입출력
│   │   ├── purview/             DLP 정책 처리와 Graph 통신
│   │   ├── telemetry/           이벤트 검증과 span 내보내기
│   │   └── shared/              공통 오류 및 JSON 타입
│   ├── test/                    TypeScript 단위 및 HTTP 계약 테스트
│   ├── package.json             npm 명령과 의존성 정의
│   └── .env.example             TypeScript 게이트웨이 설정 템플릿
│
├── obs_gateway_dotnet/          .NET 10 게이트웨이 구현
│   ├── src/ObsGateway/
│   │   ├── Program.cs           애플리케이션 조립 및 프로세스 수명 주기
│   │   ├── Config.cs            .env 로딩 및 검증
│   │   ├── Auth/                Agent 365 및 Graph 토큰 발급
│   │   ├── Http/                HTTP 라우팅과 JSON 입출력
│   │   ├── Purview/             DLP 정책 처리와 Graph 통신
│   │   ├── Telemetry/           이벤트 검증과 span 내보내기
│   │   └── Shared/              공통 오류와 보조 타입
│   ├── tests/ObsGateway.Tests/  xUnit 단위 및 HTTP 계약 테스트
│   ├── ObsGateway.slnx          .NET 솔루션
│   └── .env.example             .NET 게이트웨이 설정 템플릿
│
└── powershells/
    └── dlp-policy.ps1           Purview DLP 정책 생성 예제
```

세 게이트웨이의 내부 폴더 이름은 의도적으로 비슷하게 구성되어 있습니다.
한 구현에서 `Purview` 또는 `purview` 모듈을 이해하면 다른 구현에서도 같은
책임의 코드를 쉽게 찾을 수 있습니다.

## 사전 준비 사항

다음 항목이 준비되어 있어야 합니다.

- Python 3.11 이상(에이전트 및 Python 게이트웨이)
- TypeScript 게이트웨이를 사용할 경우 Node.js 20 이상
- .NET 게이트웨이를 사용할 경우 .NET 10 SDK
- Azure OpenAI 리소스와 배포 이름
- `DefaultAzureCredential`로 인증 가능한 Azure 사용자 또는 개발 환경
- Agent 365에서 프로비저닝한 애플리케이션 및 연결 설정
- Microsoft Purview를 사용할 수 있는 테넌트와 DLP 정책
- 게이트웨이 애플리케이션에 대한 Microsoft Graph 애플리케이션 권한
  - `ProtectionScopes.Compute.User`
  - `Content.Process.User`
  - 테넌트 시나리오에 따라 해당 `.All` 권한
  - 관리자 동의(Admin consent)

Purview 정책의 애플리케이션 위치는 `PURVIEW_APPLICATION_ID`와 일치해야
합니다. 이 값을 비워 두면 게이트웨이는 `AGENT_ID`를 사용합니다.

## 1. 저장소 준비

저장소 루트에서 에이전트용 가상 환경을 만들고 의존성을 설치합니다.

```bash
python3 -m venv agent_python/.venv
agent_python/.venv/bin/python -m pip install -r agent_python/requirements.txt
```

그다음 사용할 게이트웨이를 하나 선택합니다.

### 선택 A: Python 게이트웨이

```bash
python3 -m venv obs_gateway_python/.venv
obs_gateway_python/.venv/bin/python -m pip install -e obs_gateway_python
```

### 선택 B: TypeScript 게이트웨이

```bash
cd obs_gateway_nodejs
npm install
cd ..
```

### 선택 C: .NET 게이트웨이

```bash
cd obs_gateway_dotnet
dotnet restore
dotnet build
cd ..
```

기능과 HTTP 계약은 동일합니다. Python 생태계에 익숙하면 Python 구현을,
Node.js 운영 환경과 TypeScript 도구를 사용한다면 TypeScript 구현을,
ASP.NET Core와 .NET 운영 환경을 사용한다면 .NET 구현을 선택하면 됩니다.

## 2. 환경 변수 설정

각 프로세스는 자기 폴더의 `.env`만 읽습니다. 템플릿을 복사한 뒤 실제 값을
입력합니다.

```bash
cp agent_python/.env.example agent_python/.env
cp obs_gateway_python/.env.example obs_gateway_python/.env
# 또는 TypeScript 게이트웨이를 사용할 경우
cp obs_gateway_nodejs/.env.example obs_gateway_nodejs/.env
# 또는 .NET 게이트웨이를 사용할 경우
cp obs_gateway_dotnet/.env.example obs_gateway_dotnet/.env
```

각 `.env.example`에는 모든 지원 키와 상세 설명이 포함되어 있습니다. 특히
다음 값들을 확인하십시오.

- `agent_python/.env`
  - `AZURE_OPENAI_ENDPOINT`
  - `AZURE_OPENAI_DEPLOYMENT`
  - `AZURE_OPENAI_API_VERSION`
  - `OBS_GATEWAY_URL`
  - `OBS_GATEWAY_DLP_URL`
- 선택한 게이트웨이의 `.env`
  - `AGENT_ID`
  - `CONNECTIONS__SERVICE_CONNECTION__SETTINGS__*`
  - `AGENT365OBSERVABILITY__*`
  - `PURVIEW_APPLICATION_ID`

실제 클라이언트 비밀 값은 `.env.example`이나 Git에 커밋하지 마십시오.

### 타임아웃 권장값

`PURVIEW_TIMEOUT_SECONDS`는 DLP 평가 전체가 아니라 **Graph 요청 하나**의
제한 시간입니다. 최초 요청은 보호 범위 계산과 콘텐츠 검사를 연속으로 수행할
수 있으므로 에이전트의 전체 제한 시간을 더 크게 설정해야 합니다.

```dotenv
# 게이트웨이 .env
PURVIEW_TIMEOUT_SECONDS=20

# agent_python/.env
OBS_GATEWAY_TIMEOUT_SECONDS=60
```

## 3. 게이트웨이 실행

먼저 선택한 게이트웨이를 시작합니다.

### Python

```bash
obs_gateway_python/.venv/bin/python -m obs_gateway
```

### TypeScript 개발 모드

```bash
cd obs_gateway_nodejs
npm run dev
```

### .NET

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

둘 이상의 게이트웨이를 같은 포트에서 동시에 실행하면 `EADDRINUSE`,
"Address already in use" 또는 .NET의 주소 바인딩 오류가 발생합니다.

## 4. 관광 에이전트 실행

게이트웨이를 실행한 상태에서 새 터미널을 열고 다음 명령을 실행합니다.

```bash
agent_python/.venv/bin/python agent_python/agent.py
```

에이전트는 사용자 입력을 먼저 DLP 검사한 뒤 허용된 경우에만 Azure OpenAI를
호출합니다. 모델 응답도 다시 DLP 검사한 후 사용자에게 출력합니다.

## 5. 합성 SIT 테스트

Azure OpenAI 호출 없이 Purview 정책 결과만 확인하려면 다음 명령을 사용합니다.

```bash
agent_python/.venv/bin/python agent_python/agent.py --sit
```

기본 샘플은 `agent_python/sits.yaml`에 있습니다. 다른 파일을 사용하려면 경로를
전달합니다.

```bash
agent_python/.venv/bin/python agent_python/agent.py --sit path/to/samples.yaml
```

Azure OpenAI 호출, 응답 DLP 검사, 텔레메트리 내보내기까지 전체 흐름을
검증하려면 `--ai`를 추가합니다.

```bash
agent_python/.venv/bin/python agent_python/agent.py --sit --ai
```

`--ai`는 실제 Azure OpenAI 요청과 비용을 발생시킬 수 있습니다. 프롬프트
DLP에서 차단된 샘플은 모델에 전송되지 않습니다.

테스트 종료 코드가 0이 아니면 다음 중 하나가 발생한 것입니다.

- 실제 Purview 동작이 `sits.yaml`의 `expected_action`과 다름
- 게이트웨이 또는 Graph 요청 오류
- Azure OpenAI 오류(`--ai` 사용 시)

정책 불일치는 애플리케이션 버그가 아니라 테넌트의 DLP 규칙, 애플리케이션
위치, SIT 신뢰도 또는 샘플 형식 차이일 수도 있습니다.

## 게이트웨이 HTTP API

| 메서드 | 경로 | 설명 | 정상 상태 코드 |
|---|---|---|---:|
| `GET` | `/health` | 프로세스 상태와 DLP 활성화 여부 확인 | `200` |
| `POST` | `/v1/dlp/evaluate` | 프롬프트 또는 응답의 Purview 정책 평가 | `200` |
| `POST` | `/v1/telemetry` | 완료/실패 추론 이벤트를 Agent 365로 내보내기 | `202` |

`OBS_GATEWAY_API_KEY`를 게이트웨이에 설정했다면 에이전트에도 같은 값을
설정해야 합니다. POST 요청은 다음 헤더를 사용합니다.

```http
Authorization: Bearer <OBS_GATEWAY_API_KEY>
```

## Purview DLP 동작과 보안 원칙

- `PURVIEW_DLP_FAIL_CLOSED=true`가 기본이며 권장 설정입니다.
- Graph 인증, 네트워크, 타임아웃 또는 응답 형식 오류가 발생하면 HTTP 502를
  반환하고 해당 활동을 차단합니다.
- `PURVIEW_DLP_ENABLED=false`는 정책 검사를 의도적으로 끌 때만 사용하십시오.
- 시스템 프롬프트와 이전 대화 기록 전체는 게이트웨이에 전송하지 않습니다.
- 텔레메트리 이벤트에는 현재 사용자 입력과 해당 모델 응답만 포함됩니다.
- 차단된 모델 응답은 Agent 365 관찰성 콘텐츠로 내보내지 않습니다.
- 액세스 토큰과 클라이언트 비밀은 로그나 텔레메트리 본문에 포함하지 않습니다.

## DLP 정책 PowerShell 스크립트 주의사항

`powershells/`의 PowerShell 파일은 Microsoft Purview 테넌트 구성을 변경할 수
있습니다.

- `powershells/dlp-policy.ps1`: DLP 정책과 규칙을 생성하는 예제입니다. 파일
  안에 테넌트, 애플리케이션 및 SIT 값이 포함될 수 있으므로 실행 전에 반드시
  검토하십시오.

스크립트 실행에는 적절한 관리자 권한과 Security & Compliance PowerShell
연결이 필요합니다. 운영 테넌트에서 내용을 확인하지 않고 실행하지 마십시오.

## 테스트 및 품질 검사

### Python 게이트웨이

```bash
cd obs_gateway_python
.venv/bin/python -m unittest discover -s tests -v
```

### TypeScript 게이트웨이

```bash
cd obs_gateway_nodejs
npm run check
npm test
npm run build
```

### .NET 게이트웨이

```bash
cd obs_gateway_dotnet
dotnet restore
dotnet build
dotnet test
dotnet build -c Release
```

단위 테스트는 가짜 Graph 및 텔레메트리 의존성을 사용하므로 Azure 자격 증명이
필요하지 않고 Purview 정책을 수정하지 않습니다.

## 자주 발생하는 문제

### 포트가 이미 사용 중임

```text
EADDRINUSE: address already in use 127.0.0.1:4318
```

다른 게이트웨이가 실행 중인지 확인하십시오. Python, TypeScript, .NET 구현 중
하나만 실행하거나 `OBS_GATEWAY_PORT`와 `agent_python/.env`의 게이트웨이 URL을
함께 변경합니다.

### Python 에이전트가 먼저 타임아웃됨

에이전트의 `OBS_GATEWAY_TIMEOUT_SECONDS`가 게이트웨이의
`PURVIEW_TIMEOUT_SECONDS`보다 작으면 Graph가 응답하기 전에 에이전트가 연결을
종료할 수 있습니다. 권장값인 60초와 20초 조합을 사용해 보십시오.

### 게이트웨이가 HTTP 502를 반환함

`PURVIEW_DLP_FAIL_CLOSED=true`일 때 Graph 호출 실패는 의도적으로 차단됩니다.
게이트웨이 로그의 요청 ID와 오류 유형을 확인하고 다음을 점검하십시오.

- Graph 애플리케이션 권한과 관리자 동의
- Agent 365 연결 및 테넌트 ID
- 네트워크 및 프록시
- Purview 애플리케이션 위치
- Graph 요청 타임아웃

### 예상한 SIT가 차단되지 않음

애플리케이션이 텍스트에서 SIT를 직접 판별하는 것이 아닙니다. 실제 결과는
Purview 테넌트 정책이 결정합니다. 정책 모드, 대상 애플리케이션 ID, 규칙에
포함된 SIT, 최소 개수, 신뢰도 수준을 확인하십시오.

## 참고 문서

- [Microsoft Purview API 사용](https://learn.microsoft.com/en-us/purview/developer/use-the-api)
- [보호 범위 계산 API](https://learn.microsoft.com/en-us/graph/api/userprotectionscopecontainer-compute)
- [콘텐츠 처리 API](https://learn.microsoft.com/en-us/graph/api/userdatasecurityandgovernance-processcontent)
