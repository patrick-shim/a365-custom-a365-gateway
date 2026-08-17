"""Application composition root: config -> dependencies -> HTTP server."""

from __future__ import annotations

import logging
import sys
from dataclasses import dataclass

from .auth.token_provider import create_token_provider
from .config import AppConfig, load_config
from .http.server import GatewayServer, create_gateway_server
from .purview.dlp_service import DlpService
from .purview.graph_client import PurviewGraphClient
from .shared.errors import ConfigurationError
from .telemetry.exporter import TelemetryExporter, create_telemetry_exporter


@dataclass
class GatewayApplication:
    config: AppConfig
    server: GatewayServer
    exporter: TelemetryExporter

    def run(self) -> None:
        host = self.config.server.host
        port = self.server.server_address[1]
        print(
            "Agent 365 observability gateway listening on "
            f"http://{host}:{port}"
        )
        print(f"Purview DLP enabled: {self.server.dlp.enabled}")
        print("DLP endpoint: POST /v1/dlp/evaluate")
        print("Telemetry endpoint: POST /v1/telemetry")
        try:
            self.server.serve_forever()
        except KeyboardInterrupt:
            print("\nStopping observability gateway.")
        finally:
            self.server.server_close()
            self.exporter.shutdown()


def create_application(config: AppConfig | None = None) -> GatewayApplication:
    config = config or load_config()
    logging.basicConfig(
        level=logging.INFO,
        format="%(levelname)s %(name)s: %(message)s",
    )
    tokens = create_token_provider(config.observability.agent)
    exporter = create_telemetry_exporter(config.observability, tokens)
    graph = PurviewGraphClient(config.purview, tokens.get_graph_access_token)
    dlp = DlpService(config.purview, graph)
    server = create_gateway_server(
        config=config.server,
        exporter=exporter,
        dlp=dlp,
    )
    return GatewayApplication(config, server, exporter)


def main() -> int:
    try:
        create_application().run()
    except ConfigurationError as exc:
        print(f"Configuration error: {exc}", file=sys.stderr)
        return 2
    except Exception as exc:
        print(f"Gateway failed: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
