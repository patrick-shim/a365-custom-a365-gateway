"""Single-file Azure OpenAI chat agent with gateway-based A365 observability.

The agent makes Azure OpenAI calls and sends one JSON telemetry event per turn
to obs_gateway. Agent 365 authentication and SDK usage remain in the gateway.
Use ``--sit`` to evaluate synthetic sensitive-information samples through the
gateway without making Azure OpenAI inference calls.
"""

from __future__ import annotations

import argparse
import json
import os
import socket
import sys
import uuid
from dataclasses import dataclass
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.parse import urlparse
from urllib.request import Request, urlopen

from azure.core.credentials import TokenCredential
from azure.identity import DefaultAzureCredential, get_bearer_token_provider
from dotenv import load_dotenv
from jwt import decode as decode_jwt
from openai import AzureOpenAI
from openai.types.chat import ChatCompletion
import yaml


ENV_FILE = Path(__file__).resolve().parent / ".env"
DEFAULT_SIT_FILE = Path(__file__).resolve().parent / "sits.yaml"
TELEMETRY_SCHEMA_VERSION = "1.0"


# ---------------------------------------------------------------------------
# Configuration and shared data
# ---------------------------------------------------------------------------


def required_env(name: str) -> str:
    value = os.getenv(name, "").strip()
    if not value:
        raise RuntimeError(f"Missing required environment variable: {name}")
    return value


def env_is_true(name: str, default: bool) -> bool:
    value = os.getenv(name)
    if value is None:
        return default
    return value.strip().lower() in {"1", "true", "yes", "on"}


@dataclass(frozen=True)
class AgentSettings:
    """Azure OpenAI settings owned by this application."""

    endpoint: str
    deployment: str
    api_version: str
    scope: str
    system_prompt: str

    @classmethod
    def from_environment(cls) -> AgentSettings:
        if not ENV_FILE.is_file():
            raise RuntimeError(f"Environment file not found: {ENV_FILE}")
        load_dotenv(dotenv_path=ENV_FILE)
        return cls(
            endpoint=required_env("AZURE_OPENAI_ENDPOINT"),
            deployment=required_env("AZURE_OPENAI_DEPLOYMENT"),
            api_version=required_env("AZURE_OPENAI_API_VERSION"),
            scope=required_env("AZURE_OPENAI_SCOPE"),
            system_prompt=required_env("AZURE_OPENAI_SYSTEM_PROMPT"),
        )


@dataclass(frozen=True)
class ConversationContext:
    """Identifiers used to group turns in the A365 activity view."""

    session_id: str
    conversation_id: str

    @classmethod
    def new(cls) -> ConversationContext:
        return cls(
            session_id=str(uuid.uuid4()),
            conversation_id=str(uuid.uuid4()),
        )


@dataclass(frozen=True)
class Caller:
    """End-user information attached to the telemetry event."""

    user_id: str
    email: str | None
    name: str | None
    client_ip: str

    @classmethod
    def from_azure_credential(
        cls,
        credential: TokenCredential,
        azure_openai_scope: str,
    ) -> Caller:
        # Decode the signed-in identity only to obtain caller claims. The bearer
        # token itself is never included in the event sent to the gateway.
        access_token = credential.get_token(azure_openai_scope).token
        claims = decode_jwt(
            access_token,
            options={"verify_signature": False, "verify_aud": False},
        )
        user_id = os.getenv("CALLER_USER_ID") or claims.get("oid")
        if not user_id:
            raise RuntimeError(
                "Set CALLER_USER_ID because the Azure credential has no user object ID"
            )
        return cls(
            user_id=user_id,
            email=os.getenv("CALLER_USER_EMAIL")
            or claims.get("preferred_username")
            or claims.get("upn"),
            name=os.getenv("CALLER_USER_NAME") or claims.get("name"),
            client_ip=os.getenv("CALLER_CLIENT_IP", "127.0.0.1"),
        )


@dataclass(frozen=True)
class DlpDecision:
    """Purview's allow/block decision returned by obs_gateway."""

    allowed: bool
    reason: str | None


@dataclass(frozen=True)
class SitSample:
    """One synthetic content sample and its expected Purview action."""

    sample_id: str
    sit_type: str
    content: str
    expected_action: str


def load_sit_samples(path: Path) -> list[SitSample]:
    """Load and validate every synthetic SIT sample from a YAML file."""

    if not path.is_file():
        raise RuntimeError(f"SIT sample file not found: {path}")
    try:
        document = yaml.safe_load(path.read_text(encoding="utf-8"))
    except yaml.YAMLError as exc:
        raise RuntimeError(f"Invalid SIT YAML in {path}: {exc}") from exc

    if not isinstance(document, dict):
        raise RuntimeError("SIT YAML must contain a top-level object")
    raw_samples = document.get("samples")
    if not isinstance(raw_samples, list) or not raw_samples:
        raise RuntimeError("SIT YAML must contain a non-empty 'samples' list")

    default_action = str(document.get("expected_action", "block")).lower()
    samples: list[SitSample] = []
    seen_ids: set[str] = set()
    for position, item in enumerate(raw_samples, start=1):
        if not isinstance(item, dict):
            raise RuntimeError(f"SIT sample {position} must be an object")

        sample_id = str(item.get("id", "")).strip()
        sit_type = str(item.get("type", "")).strip()
        content = str(item.get("content", "")).strip()
        expected_action = str(
            item.get("expected_action", default_action)
        ).strip().lower()
        if not sample_id or not sit_type or not content:
            raise RuntimeError(
                f"SIT sample {position} requires non-empty id, type, and content"
            )
        if sample_id in seen_ids:
            raise RuntimeError(f"Duplicate SIT sample id: {sample_id}")
        if expected_action not in {"allow", "block"}:
            raise RuntimeError(
                f"SIT sample {sample_id} expected_action must be allow or block"
            )

        seen_ids.add(sample_id)
        samples.append(
            SitSample(
                sample_id=sample_id,
                sit_type=sit_type,
                content=content,
                expected_action=expected_action,
            )
        )
    return samples


# ---------------------------------------------------------------------------
# Telemetry gateway client
# ---------------------------------------------------------------------------


class TelemetryClient:
    """Build and POST inference events without importing the Agent 365 SDK."""

    def __init__(
        self,
        *,
        gateway_url: str,
        dlp_url: str,
        model: str,
        inference_endpoint: str,
        caller: Caller,
        channel: str,
        timeout_seconds: float,
        delivery_required: bool,
        api_key: str | None,
    ) -> None:
        self.gateway_url = gateway_url
        self.dlp_url = dlp_url
        self.model = model
        self.caller = caller
        self.channel = channel
        self.timeout_seconds = timeout_seconds
        self.delivery_required = delivery_required
        self.api_key = api_key

        parsed_endpoint = urlparse(inference_endpoint)
        self.inference_hostname = parsed_endpoint.hostname or socket.gethostname()
        self.inference_port = parsed_endpoint.port or 443

    @classmethod
    def from_environment(
        cls,
        *,
        credential: TokenCredential,
        settings: AgentSettings,
    ) -> TelemetryClient:
        gateway_url = required_env("OBS_GATEWAY_URL")
        return cls(
            gateway_url=gateway_url,
            dlp_url=os.getenv("OBS_GATEWAY_DLP_URL")
            or f"{gateway_url.rsplit('/', 1)[0]}/dlp/evaluate",
            model=settings.deployment,
            inference_endpoint=settings.endpoint,
            caller=Caller.from_azure_credential(credential, settings.scope),
            channel=os.getenv("TELEMETRY_CHANNEL", "console"),
            timeout_seconds=float(os.getenv("OBS_GATEWAY_TIMEOUT_SECONDS", "10")),
            delivery_required=env_is_true("OBS_GATEWAY_REQUIRED", True),
            api_key=os.getenv("OBS_GATEWAY_API_KEY") or None,
        )

    def evaluate_content(
        self,
        *,
        content: str,
        activity: str,
        context: ConversationContext,
        sequence_number: int,
    ) -> DlpDecision:
        """Ask the gateway to enforce Purview policy before content proceeds."""

        if not content:
            return DlpDecision(allowed=True, reason="Content is empty")
        response = self._post_json(
            self.dlp_url,
            {
                "user_id": self.caller.user_id,
                "content": content,
                "activity": activity,
                "conversation_id": context.conversation_id,
                "sequence_number": sequence_number,
                "client_ip": self.caller.client_ip,
            },
        )
        allowed = response.get("allowed")
        if not isinstance(allowed, bool):
            raise RuntimeError("gateway returned an invalid DLP decision")
        reason = response.get("reason")
        return DlpDecision(
            allowed=allowed,
            reason=reason if isinstance(reason, str) else None,
        )

    def record_completion(
        self,
        *,
        user_input: str,
        answer: str,
        response: ChatCompletion,
        context: ConversationContext,
    ) -> None:
        """Report a successful model call, including usage and finish reason."""

        usage = response.usage
        self._send(
            self._build_event(
                user_input=user_input,
                answer=answer,
                context=context,
                input_tokens=usage.prompt_tokens if usage else None,
                output_tokens=usage.completion_tokens if usage else None,
                finish_reason=response.choices[0].finish_reason,
            )
        )

    def record_failure(
        self,
        *,
        user_input: str,
        error: Exception,
        context: ConversationContext,
    ) -> None:
        """Report a failed model call so it also appears in A365 activity."""

        self._send(
            self._build_event(
                user_input=user_input,
                answer="",
                context=context,
                error=error,
            )
        )

    def _build_event(
        self,
        *,
        user_input: str,
        answer: str,
        context: ConversationContext,
        input_tokens: int | None = None,
        output_tokens: int | None = None,
        finish_reason: str | None = None,
        error: Exception | None = None,
    ) -> dict[str, object]:
        # Only the current user turn and answer cross the process boundary.
        # The system prompt and previous conversation history remain local.
        event: dict[str, object] = {
            "schema_version": TELEMETRY_SCHEMA_VERSION,
            "event_id": str(uuid.uuid4()),
            "session_id": context.session_id,
            "conversation_id": context.conversation_id,
            "channel": self.channel,
            "input": user_input,
            "output": answer,
            "model": self.model,
            "provider_name": "azure-openai",
            "inference_endpoint": {
                "hostname": self.inference_hostname,
                "port": self.inference_port,
            },
            "caller": {
                "id": self.caller.user_id,
                "email": self.caller.email,
                "name": self.caller.name,
                "client_ip": self.caller.client_ip,
            },
            "usage": {
                "input_tokens": input_tokens,
                "output_tokens": output_tokens,
            },
            "finish_reason": finish_reason,
        }
        if error is not None:
            event["error"] = {
                "type": type(error).__name__,
                "message": str(error),
            }
        return event

    def _send(self, event: dict[str, object]) -> None:
        try:
            self._post_json(self.gateway_url, event)
        except Exception as exc:
            if self.delivery_required:
                raise RuntimeError(f"telemetry delivery failed: {exc}") from exc
            print(f"Telemetry warning: {exc}", file=sys.stderr)

    def _post_json(
        self,
        url: str,
        payload: dict[str, object],
    ) -> dict[str, object]:
        headers = {"Content-Type": "application/json"}
        if self.api_key:
            headers["Authorization"] = f"Bearer {self.api_key}"

        request = Request(
            url,
            data=json.dumps(payload).encode("utf-8"),
            headers=headers,
            method="POST",
        )
        try:
            with urlopen(request, timeout=self.timeout_seconds) as response:
                if response.status not in {200, 202}:
                    raise RuntimeError(f"gateway returned HTTP {response.status}")
                raw_body = response.read()
                if not raw_body:
                    return {}
                parsed = json.loads(raw_body)
                if not isinstance(parsed, dict):
                    raise RuntimeError("gateway returned an invalid JSON response")
                return parsed
        except HTTPError as exc:
            detail = exc.read().decode("utf-8", errors="replace")
            raise RuntimeError(
                f"gateway returned HTTP {exc.code}: {detail}"
            ) from exc
        except URLError as exc:
            raise RuntimeError(f"cannot reach gateway: {exc.reason}") from exc


# ---------------------------------------------------------------------------
# Azure OpenAI chat
# ---------------------------------------------------------------------------


def build_openai_client(
    settings: AgentSettings,
    credential: DefaultAzureCredential,
) -> AzureOpenAI:
    token_provider = get_bearer_token_provider(credential, settings.scope)
    return AzureOpenAI(
        api_version=settings.api_version,
        azure_endpoint=settings.endpoint,
        azure_ad_token_provider=token_provider,
    )


def run_chat() -> None:
    settings = AgentSettings.from_environment()
    credential = DefaultAzureCredential()
    client = build_openai_client(settings, credential)
    telemetry = TelemetryClient.from_environment(
        credential=credential,
        settings=settings,
    )

    messages: list[dict[str, str]] = [
        {"role": "system", "content": settings.system_prompt}
    ]
    context = ConversationContext.new()
    sequence_number = 0

    print(
        "Azure OpenAI tourist chat. Telemetry is sent through obs_gateway. "
        "Type /exit to quit or /clear to reset."
    )
    while True:
        try:
            user_input = input("You: ").strip()
        except (EOFError, KeyboardInterrupt):
            print("\nGoodbye!")
            return

        if not user_input:
            continue
        if user_input.lower() in {"/exit", "/quit"}:
            print("Goodbye!")
            return
        if user_input.lower() == "/clear":
            messages[:] = [{"role": "system", "content": settings.system_prompt}]
            context = ConversationContext.new()
            sequence_number = 0
            print("Conversation cleared.")
            continue

        current_sequence = sequence_number
        sequence_number += 1

        # uploadText is evaluated before the prompt can reach Azure OpenAI.
        prompt_decision = telemetry.evaluate_content(
            content=user_input,
            activity="uploadText",
            context=context,
            sequence_number=current_sequence,
        )
        if not prompt_decision.allowed:
            print("Blocked by Microsoft Purview DLP policy.\n")
            continue

        messages.append({"role": "user", "content": user_input})
        try:
            # This remains the normal application inference call.
            response = client.chat.completions.create(
                model=settings.deployment,
                messages=messages,
                max_completion_tokens=4096,
            )
            answer = response.choices[0].message.content or ""
        except Exception as exc:
            telemetry.record_failure(
                user_input=user_input,
                error=exc,
                context=context,
            )
            messages.pop()
            raise

        # downloadText is evaluated before the response is displayed or exported.
        response_decision = telemetry.evaluate_content(
            content=answer,
            activity="downloadText",
            context=context,
            sequence_number=current_sequence,
        )
        if not response_decision.allowed:
            telemetry.record_failure(
                user_input=user_input,
                error=RuntimeError("Model response blocked by Purview DLP policy"),
                context=context,
            )
            messages.pop()
            print("The model response was blocked by Microsoft Purview DLP policy.\n")
            continue

        telemetry.record_completion(
            user_input=user_input,
            answer=answer,
            response=response,
            context=context,
        )
        messages.append({"role": "assistant", "content": answer})
        print(f"Assistant: {answer}\n")


def run_sit_batch(path: Path, *, use_ai: bool = False) -> int:
    """Evaluate synthetic samples, optionally using the complete AI turn path."""

    samples = load_sit_samples(path)
    settings = AgentSettings.from_environment()
    credential = DefaultAzureCredential()
    client = build_openai_client(settings, credential) if use_ai else None
    gateway = TelemetryClient.from_environment(
        credential=credential,
        settings=settings,
    )
    context = ConversationContext.new()
    matched = 0
    mismatches: list[str] = []
    errors: list[str] = []
    ai_calls = 0
    ai_completions = 0
    response_blocks = 0

    print(
        f"Evaluating {len(samples)} synthetic SIT samples from {path}."
    )
    if use_ai:
        print(
            "End-to-end mode enabled: samples allowed by prompt DLP will call "
            "Azure OpenAI, pass through response DLP, and export telemetry."
        )
    else:
        print("DLP-only mode: Azure OpenAI will not be called.")

    for sequence_number, sample in enumerate(samples):
        try:
            decision = gateway.evaluate_content(
                content=sample.content,
                activity="uploadText",
                context=context,
                sequence_number=sequence_number,
            )
            actual_action = "allow" if decision.allowed else "block"
            if actual_action == sample.expected_action:
                matched += 1
            else:
                mismatches.append(
                    f"{sample.sample_id} ({sample.sit_type}): "
                    f"expected {sample.expected_action}, received {actual_action}"
                )

            # Prompt DLP remains the enforcement boundary. Even in --ai mode,
            # blocked synthetic content must never reach Azure OpenAI.
            if use_ai and decision.allowed:
                assert client is not None
                ai_calls += 1
                messages = [
                    {"role": "system", "content": settings.system_prompt},
                    {"role": "user", "content": sample.content},
                ]
                try:
                    response = client.chat.completions.create(
                        model=settings.deployment,
                        messages=messages,
                        max_completion_tokens=4096,
                    )
                    answer = response.choices[0].message.content or ""
                except Exception as exc:
                    gateway.record_failure(
                        user_input=sample.content,
                        error=exc,
                        context=context,
                    )
                    raise

                response_decision = gateway.evaluate_content(
                    content=answer,
                    activity="downloadText",
                    context=context,
                    sequence_number=sequence_number,
                )
                if not response_decision.allowed:
                    response_blocks += 1
                    gateway.record_failure(
                        user_input=sample.content,
                        error=RuntimeError(
                            "Model response blocked by Purview DLP policy"
                        ),
                        context=context,
                    )
                else:
                    gateway.record_completion(
                        user_input=sample.content,
                        answer=answer,
                        response=response,
                        context=context,
                    )
                    ai_completions += 1
        except Exception as exc:
            errors.append(
                f"{sample.sample_id} ({sample.sit_type}): {type(exc).__name__}: {exc}"
            )

        completed = sequence_number + 1
        if completed % 25 == 0 or completed == len(samples):
            print(
                f"Progress: {completed}/{len(samples)} "
                f"(matched={matched}, mismatched={len(mismatches)}, "
                f"errors={len(errors)}, ai_calls={ai_calls})"
            )

    print(
        f"SIT batch complete: {matched} matched, "
        f"{len(mismatches)} mismatched, {len(errors)} errors."
    )
    if use_ai:
        print(
            f"AI results: {ai_calls} calls, {ai_completions} completed and "
            f"exported, {response_blocks} responses blocked."
        )
    for problem in mismatches + errors:
        print(f"- {problem}")
    return 0 if not mismatches and not errors else 1


# ---------------------------------------------------------------------------
# Program entry point
# ---------------------------------------------------------------------------


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Azure OpenAI tourist chat with Agent 365 integration"
    )
    parser.add_argument(
        "--sit",
        nargs="?",
        const=DEFAULT_SIT_FILE,
        type=Path,
        metavar="YAML_FILE",
        help=(
            "batch-evaluate synthetic SIT samples through Purview; "
            f"defaults to {DEFAULT_SIT_FILE.name}"
        ),
    )
    parser.add_argument(
        "--ai",
        action="store_true",
        help=(
            "with --sit, run allowed samples through Azure OpenAI, response "
            "DLP, and A365 telemetry"
        ),
    )
    args = parser.parse_args()
    if args.ai and args.sit is None:
        parser.error("--ai requires --sit")
    return args


def main() -> int:
    try:
        args = parse_args()
        if args.sit is not None:
            return run_sit_batch(
                args.sit.expanduser().resolve(),
                use_ai=args.ai,
            )
        run_chat()
    except RuntimeError as exc:
        print(f"Configuration or telemetry error: {exc}", file=sys.stderr)
        return 2
    except Exception as exc:
        print(f"Azure OpenAI request failed: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
