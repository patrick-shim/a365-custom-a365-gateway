"""Load .env once and convert environment values into typed configuration."""

from __future__ import annotations

import os
from dataclasses import dataclass
from pathlib import Path

from dotenv import load_dotenv

from .shared.errors import ConfigurationError


PROJECT_DIR = Path(__file__).resolve().parents[2]
ENV_FILE = PROJECT_DIR / ".env"


@dataclass(frozen=True)
class ServerConfig:
    host: str
    port: int
    api_key: str | None
    max_request_bytes: int


@dataclass(frozen=True)
class PurviewConfig:
    application_id: str
    app_name: str
    app_version: str
    graph_base_url: str
    request_timeout_seconds: float
    scope_cache_seconds: float
    enabled: bool
    fail_closed: bool


@dataclass(frozen=True)
class AgentConfig:
    agent_id: str
    agent_name: str
    agent_description: str
    agent_blueprint_id: str
    tenant_id: str


@dataclass(frozen=True)
class ObservabilityConfig:
    enabled: bool
    remote_export_enabled: bool
    console_enabled: bool
    use_s2s_endpoint: bool
    log_level: str
    agent: AgentConfig


@dataclass(frozen=True)
class AppConfig:
    server: ServerConfig
    purview: PurviewConfig
    observability: ObservabilityConfig


def load_config(env_file: Path = ENV_FILE) -> AppConfig:
    """Load and validate every setting before any service is constructed."""

    if not env_file.is_file():
        raise ConfigurationError(f"Environment file not found: {env_file}")
    load_dotenv(dotenv_path=env_file)

    observability_enabled = _env_bool("ENABLE_A365_OBSERVABILITY", True)
    return AppConfig(
        server=ServerConfig(
            host=_env_text("OBS_GATEWAY_HOST", "127.0.0.1"),
            port=_env_int("OBS_GATEWAY_PORT", 4318, minimum=1, maximum=65_535),
            api_key=_optional_env("OBS_GATEWAY_API_KEY"),
            max_request_bytes=_env_int(
                "OBS_GATEWAY_MAX_REQUEST_BYTES",
                1_048_576,
                minimum=1,
            ),
        ),
        purview=PurviewConfig(
            application_id=(
                _optional_env("PURVIEW_APPLICATION_ID")
                or _required_env("AGENT_ID")
            ),
            app_name=_env_text(
                "PURVIEW_APP_NAME", "Agent 365 Observability Gateway"
            ),
            app_version=_env_text("PURVIEW_APP_VERSION", "1.0"),
            graph_base_url=_env_text(
                "PURVIEW_GRAPH_BASE_URL", "https://graph.microsoft.com/v1.0"
            ).rstrip("/"),
            request_timeout_seconds=_env_float(
                "PURVIEW_TIMEOUT_SECONDS", 15.0, minimum=0.001
            ),
            scope_cache_seconds=_env_float(
                "PURVIEW_SCOPE_CACHE_SECONDS", 3600.0, minimum=0.0
            ),
            enabled=_env_bool("PURVIEW_DLP_ENABLED", True),
            fail_closed=_env_bool("PURVIEW_DLP_FAIL_CLOSED", True),
        ),
        observability=ObservabilityConfig(
            enabled=observability_enabled,
            remote_export_enabled=(
                observability_enabled
                and _env_bool("ENABLE_A365_OBSERVABILITY_EXPORTER", True)
            ),
            console_enabled=_env_bool("A365_OBSERVABILITY_CONSOLE", False),
            use_s2s_endpoint=_env_bool("A365_USE_S2S_ENDPOINT", True),
            log_level=_env_text("A365_OBSERVABILITY_LOG_LEVEL", "INFO").upper(),
            agent=AgentConfig(
                agent_id=_required_env("AGENT365OBSERVABILITY__AGENTID"),
                agent_name=_required_env("AGENT365OBSERVABILITY__AGENTNAME"),
                agent_description=_required_env(
                    "AGENT365OBSERVABILITY__AGENTDESCRIPTION"
                ),
                agent_blueprint_id=_required_env(
                    "AGENT365OBSERVABILITY__AGENTBLUEPRINTID"
                ),
                tenant_id=_required_env("AGENT365OBSERVABILITY__TENANTID"),
            ),
        ),
    )


def _optional_env(name: str) -> str | None:
    value = os.getenv(name, "").strip()
    return value or None


def _required_env(name: str) -> str:
    value = _optional_env(name)
    if value is None:
        raise ConfigurationError(f"{name} is required")
    return value


def _env_text(name: str, default: str) -> str:
    return _optional_env(name) or default


def _env_bool(name: str, default: bool) -> bool:
    value = _optional_env(name)
    if value is None:
        return default
    normalized = value.lower()
    if normalized in {"1", "true", "yes", "on"}:
        return True
    if normalized in {"0", "false", "no", "off"}:
        return False
    raise ConfigurationError(f"{name} must be true or false")


def _env_float(name: str, default: float, *, minimum: float) -> float:
    raw = _optional_env(name)
    try:
        value = default if raw is None else float(raw)
    except ValueError as exc:
        raise ConfigurationError(f"{name} must be a number") from exc
    if value < minimum:
        raise ConfigurationError(f"{name} must be >= {minimum:g}")
    return value


def _env_int(
    name: str,
    default: int,
    *,
    minimum: int,
    maximum: int | None = None,
) -> int:
    raw = _optional_env(name)
    try:
        value = default if raw is None else int(raw)
    except ValueError as exc:
        raise ConfigurationError(f"{name} must be an integer") from exc
    if value < minimum or (maximum is not None and value > maximum):
        upper = f" and <= {maximum}" if maximum is not None else ""
        raise ConfigurationError(f"{name} must be >= {minimum}{upper}")
    return value
