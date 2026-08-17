# Agent 365 관찰성 게이트웨이 — TypeScript 구현

이 디렉터리는 관광 에이전트의 Microsoft Purview DLP 검사와 Agent 365
관찰성 내보내기를 담당하는 Node.js/TypeScript 게이트웨이입니다.

`../obs_gateway/`의 Python 구현과 같은 JSON, 환경 변수 및 HTTP 응답 계약을
사용합니다. Python 에이전트 코드를 변경하지 않고 두 구현을 교체할 수 있지만,
동일한 호스트와 포트에서는 하나만 실행해야 합니다.

## 제공하는 API

| 메서드 | 경로 | 역할 | 정상 응답 |
|---|---|---|---:|
| `GET` | `/health` | 서버 상태와 DLP 활성화 여부 확인 | `200` |
| `POST` | `/v1/dlp/evaluate` | 프롬프트 또는 모델 응답의 정책 평가 | `200` |
| `POST` | `/v1/telemetry` | 텔레메트리 검증 및 Agent 365 내보내기 | `202` |

## 처리 흐름

```text
HTTP 요청
  -> API 키와 JSON 본문 검증
  -> DLP 또는 텔레메트리 계약으로 변환
  -> 해당 서비스 실행
  -> 일관된 JSON 응답 반환
```

DLP의 정책 판단은 `DlpService`가 담당하고, 인증된 Microsoft Graph HTTP 통신은
`PurviewGraphClient`가 담당합니다. 이 구분 덕분에 정책 로직을 실제 Graph나
Azure 자격 증명 없이 테스트할 수 있습니다.

## 프로젝트 구조

```text
obs_gateway_nodejs/
├── src/
│   ├── index.ts                         설정과 의존성 조립, 서버 수명 주기
│   ├── config.ts                        .env 로딩과 타입/범위 검증
│   │
│   ├── auth/
│   │   └── token-provider.ts            Agentic 토큰 교환과 토큰 캐시
│   │
│   ├── http/
│   │   ├── server.ts                    라우팅, 상태 코드, 요청 ID
│   │   ├── request.ts                   API 키와 JSON 요청 본문 검증
│   │   └── response.ts                  JSON 응답 작성
│   │
│   ├── purview/
│   │   ├── dlp-types.ts                 DLP 입력/결정/보호 범위 타입
│   │   ├── dlp-service.ts               정책 평가와 보호 범위 캐시
│   │   └── purview-graph-client.ts      Microsoft Graph JSON 전송
│   │
│   ├── telemetry/
│   │   ├── telemetry-event.ts           텔레메트리 계약 검증
│   │   └── telemetry-exporter.ts        Agent 365 span 구성 및 내보내기
│   │
│   └── shared/
│       ├── errors.ts                    설정, 검증, Graph 오류
│       └── types.ts                     공통 JSON 타입
│
├── test/
│   ├── dlp-service.test.ts              정책, 캐시, 오류 동작 테스트
│   ├── server.test.ts                   HTTP 계약 테스트
│   └── telemetry-event.test.ts          이벤트 검증 테스트
├── package.json                         npm 명령 및 의존성
├── tsconfig.json                        TypeScript 컴파일 설정
├── .env                                 실제 로컬 설정(커밋 금지)
└── .env.example                         전체 설정 키와 상세 설명
```

처음 코드를 살펴볼 때는 `src/index.ts`부터 시작하십시오. 설정을 읽고 토큰
provider, telemetry exporter, Graph client, DLP service, HTTP server를 어떤
순서로 만드는지 한눈에 볼 수 있습니다.

## 요구 사항

- Node.js 20 이상
- npm
- Agent 365에서 프로비저닝한 연결 설정
- 필요한 Microsoft Graph 애플리케이션 권한과 관리자 동의
- 애플리케이션 위치와 SIT 규칙이 구성된 Microsoft Purview DLP 정책

## 설치

```bash
cd obs_gateway_nodejs
npm install
```

## 환경 변수 설정

```bash
cd obs_gateway_nodejs
cp .env.example .env
```

`.env.example`에는 지원되는 모든 키가 빠짐없이 포함되어 있습니다. 각 키의
목적, 기본값, 형식 및 보안 주의사항을 읽고 빈 값을 채우십시오.

주요 설정 그룹:

- HTTP 서버: `OBS_GATEWAY_*`
- Purview DLP: `PURVIEW_*`
- Agent 365 span 및 exporter: `ENABLE_A365_*`, `A365_*`
- Agent 365 연결: `CONNECTIONS__SERVICE_CONNECTION__*`
- 에이전트 메타데이터: `AGENT365OBSERVABILITY__*`

`PURVIEW_APPLICATION_ID`를 비워 두면 `AGENT_ID`를 사용합니다. 이 ID는
Purview DLP 정책의 애플리케이션 위치와 일치해야 합니다.

실제 클라이언트 비밀은 `.env.example`이나 Git에 커밋하지 마십시오.

## 개발 모드 실행

```bash
cd obs_gateway_nodejs
npm run dev
```

`tsx`가 `src/index.ts`를 직접 실행합니다. 정상적으로 시작되면 다음 메시지가
표시됩니다.

```text
Agent 365 observability gateway listening on http://127.0.0.1:4318
Purview DLP enabled: true
DLP endpoint: POST /v1/dlp/evaluate
Telemetry endpoint: POST /v1/telemetry
```

다른 터미널에서 상태를 확인합니다.

```bash
curl http://127.0.0.1:4318/health
```

종료하려면 `Ctrl+C`를 누릅니다.

## 빌드 후 실행

운영 방식에 가까운 컴파일 실행은 다음과 같습니다.

```bash
cd obs_gateway_nodejs
npm run build
npm start
```

`npm run build`는 TypeScript를 `dist/`에 컴파일하고, `npm start`는
`dist/src/index.js`를 실행합니다.

## npm 명령

| 명령 | 설명 |
|---|---|
| `npm run dev` | `tsx`로 TypeScript 소스를 직접 실행 |
| `npm run check` | 파일을 생성하지 않고 TypeScript 타입 검사 |
| `npm test` | Node 테스트 러너로 모든 테스트 실행 |
| `npm run build` | 실행 가능한 JavaScript와 선언 파일 생성 |
| `npm start` | 컴파일된 게이트웨이 실행 |

변경 후 권장 검증 순서:

```bash
npm run check
npm test
npm run build
```

테스트는 가짜 Graph 및 telemetry exporter를 사용하므로 Azure 자격 증명이
필요하지 않고 실제 Purview 정책을 수정하지 않습니다.

## DLP 평가 세부 흐름

1. `DlpService`가 사용자별 보호 범위를 캐시에서 조회합니다.
2. 캐시가 없거나 만료되면 Graph의 `protectionScopes/compute`를 호출합니다.
3. 보호 범위 자체에 block 동작이 있으면 민감 콘텐츠를 추가 전송하지 않고
   즉시 차단합니다.
4. 활동이 범위에 포함되면 Graph의 `processContent`를 호출합니다.
5. Graph가 정책 변경을 알리면 보호 범위를 한 번 갱신하고 다시 평가합니다.
6. `restrictAccess/block` 동작이 있으면 `allowed: false`를 반환합니다.

동일 사용자에 대한 보호 범위 요청이 이미 진행 중이면 다른 요청은 같은
Promise를 공유하여 중복 Graph 호출을 줄입니다.

## 타임아웃과 fail-closed

`PURVIEW_TIMEOUT_SECONDS`는 Graph 요청 하나에 적용됩니다. 전체 DLP 평가는
보호 범위 계산과 콘텐츠 처리 등 여러 Graph 요청을 포함할 수 있습니다.

```dotenv
# obs_gateway_nodejs/.env
PURVIEW_TIMEOUT_SECONDS=20

# ../agent/.env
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

- 바깥쪽 `invoke_agent`: 전체 에이전트 요청/응답
- 안쪽 `chat`: Azure OpenAI 추론

이벤트에는 현재 사용자 입력과 해당 응답, 토큰 수, 종료 사유, 호출자 정보,
세션 및 대화 ID가 포함됩니다. 시스템 프롬프트와 전체 이전 대화 기록은
게이트웨이로 전송하지 않습니다.

`A365_OBSERVABILITY_CONSOLE=true`는 디버깅에 유용하지만 콘솔에 프롬프트와
응답 내용이 나타날 수 있으므로 운영 환경에서는 주의해서 사용하십시오.

## 실제 연동 확인

게이트웨이를 실행한 뒤 저장소 루트에서 DLP 전용 테스트를 수행할 수 있습니다.

```bash
agent/.venv/bin/python agent/agent.py --sit
```

Azure OpenAI와 텔레메트리까지 포함하려면 다음을 사용합니다.

```bash
agent/.venv/bin/python agent/agent.py --sit --ai
```

`--ai`는 실제 모델 호출과 비용을 발생시킬 수 있습니다.

## 문제 해결

### `EADDRINUSE`

포트 4318을 다른 프로세스가 사용 중입니다. Python 게이트웨이가 실행 중인지
확인하고 한 구현만 실행하십시오. 포트를 바꾸면 `agent/.env`의 두 게이트웨이
URL도 함께 변경해야 합니다.

### `Cannot reach Microsoft Graph` 또는 Graph 타임아웃

네트워크, 프록시, Graph 권한, 관리자 동의 및 토큰 발급 설정을 확인하십시오.
에이전트의 전체 제한 시간이 Graph 요청 하나의 제한 시간보다 충분히 큰지도
확인하십시오.

### HTTP 502

fail-closed 설정에서 Purview 평가를 안전하게 완료하지 못했다는 뜻입니다.
로그에 표시된 `request_id`와 구체적인 오류 유형을 이용해 요청을 추적하십시오.

### 예상한 민감 정보가 허용됨

게이트웨이가 SIT를 직접 판별하는 것은 아닙니다. Purview 정책의 대상
애플리케이션, 규칙 모드, SIT, 최소 개수 및 신뢰도 설정을 확인하십시오.
