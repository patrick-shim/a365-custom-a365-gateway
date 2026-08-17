from __future__ import annotations

import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from obs_gateway.config import load_config
from obs_gateway.shared.errors import ConfigurationError


REQUIRED_ENV = """
AGENT_ID=purview-app
AGENT365OBSERVABILITY__AGENTID=agent-id
AGENT365OBSERVABILITY__AGENTNAME=Test Agent
AGENT365OBSERVABILITY__AGENTDESCRIPTION=Test description
AGENT365OBSERVABILITY__AGENTBLUEPRINTID=blueprint-id
AGENT365OBSERVABILITY__TENANTID=tenant-id
"""


class ConfigTests(unittest.TestCase):
    def test_loads_typed_defaults(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / ".env"
            env_file.write_text(REQUIRED_ENV, encoding="utf-8")
            with patch.dict(os.environ, {}, clear=True):
                config = load_config(env_file)
        self.assertEqual(config.server.port, 4318)
        self.assertEqual(config.purview.application_id, "purview-app")
        self.assertEqual(config.purview.request_timeout_seconds, 15.0)

    def test_rejects_invalid_boolean(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / ".env"
            env_file.write_text(
                REQUIRED_ENV + "PURVIEW_DLP_ENABLED=perhaps\n",
                encoding="utf-8",
            )
            with patch.dict(os.environ, {}, clear=True):
                with self.assertRaisesRegex(
                    ConfigurationError, "must be true or false"
                ):
                    load_config(env_file)


if __name__ == "__main__":
    unittest.main()
