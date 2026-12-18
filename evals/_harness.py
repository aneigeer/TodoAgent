"""Shared CLI helpers for TodoAgent evaluation drivers."""

from __future__ import annotations

import os
import shutil
from pathlib import Path


def resolve_dotnet() -> str:
    env_dotnet = os.environ.get("DOTNET_BIN")
    if env_dotnet and Path(env_dotnet).exists():
        return env_dotnet
    user_local = Path.home() / "AppData" / "Local" / "Microsoft" / "dotnet" / "dotnet.exe"
    if user_local.exists():
        return str(user_local)
    found = shutil.which("dotnet")
    if found:
        return found
    raise FileNotFoundError("Could not locate 'dotnet' CLI. Set DOTNET_BIN or add dotnet to PATH.")


def resolve_mcp_command(repo_root: Path, dotnet: str) -> list[str]:
    for config in ("Release", "Debug"):
        dll = repo_root / "src" / "TodoAgent.McpServer" / "bin" / config / "net8.0" / "TodoAgent.McpServer.dll"
        if dll.exists():
            return [dotnet, str(dll)]
    return [dotnet, "run", "--project", str(repo_root / "src" / "TodoAgent.McpServer"), "--configuration", "Release", "--"]


def percentile(values: list[float], p: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    idx = int(round((p / 100.0) * (len(ordered) - 1)))
    return ordered[max(0, min(idx, len(ordered) - 1))]
