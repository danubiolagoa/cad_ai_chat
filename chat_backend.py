"""CAD AI Chat for ZWCAD — Local HTTP chat backend for ZWCAD 2025 Mini-Chat Palette (MCPCHAT).
Routes prompts to Gemini CLI, Claude Code, Codex, OpenCode, or Antigravity (agy),
with per-DWG persistent chat memory, NDJSON streaming (thinking + tool events),
cancellation, provider/model discovery, and live zwcad-mcp bridge integration.
"""

from __future__ import annotations

import datetime
import http.server
import json
import os
import queue
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from typing import Any

if sys.platform == "win32":
    import winreg

PORT = 18434
VERSION = "0.2.0"
ZWCAD_BRIDGE_URL = "http://127.0.0.1:18432"
BASE_DIR = os.path.dirname(os.path.abspath(__file__))

SYSTEM_HINT = (
    "Voce esta respondendo dentro do mini-chat do ZWCAD 2025. "
    "Use o servidor MCP 'zwcad' (ou a ponte HTTP em http://127.0.0.1:18432) para ler, desenhar "
    "e executar comandos no desenho aberto em tempo real. "
    "Para descobrir e usar rotinas LISP instaladas no ZWCAD do usuario, use as ferramentas "
    "zwcad_list_lisps, zwcad_load_lisp e zwcad_run_lisp. "
    "Responda de forma objetiva e em portugues."
)

PROVIDER_CATALOG: list[dict[str, Any]] = [
    {
        "id": "gemini",
        "name": "Gemini / Antigravity",
        "cmds": ["agy", "gemini"],
        "models": ["gemini-3.1-pro-preview", "gemini-3-flash-preview", "gemini-2.5-pro", "gemini-2.5-flash"],
        "default_model": "",
    },
    {
        "id": "claude",
        "name": "Claude Code",
        "cmds": ["claude"],
        "models": ["sonnet", "opus", "haiku", "claude-sonnet-4-6", "claude-opus-4-6", "claude-haiku-4-5"],
        "default_model": "",
    },
    {
        "id": "codex",
        "name": "Codex",
        "cmds": ["codex"],
        "models": ["gpt-5.4", "gpt-5.3-codex", "o3", "o4-mini"],
        "default_model": "",
    },
    {
        "id": "opencode",
        "name": "OpenCode",
        "cmds": ["opencode"],
        "models": [],
        "default_model": "",
    },
    {
        "id": "deepseek",
        "name": "DeepSeek (Harness)",
        "cmds": ["dsh"],
        "models": ["deepseek-flash", "deepseek-pro", "deepseek-chat", "deepseek-reasoner"],
        "default_model": "deepseek-flash",
    },
]

_MODELS_CACHE_TTL_SEC = 300.0
_models_cache_lock = threading.Lock()
_models_cache: dict[str, Any] = {"ts": 0.0, "providers": None}

_session_locks_guard = threading.Lock()
_session_locks: dict[str, threading.Lock] = {}
_config_lock = threading.Lock()
_active_runs_lock = threading.Lock()
_active_runs: dict[str, dict[str, Any]] = {}


def _now_iso() -> str:
    return datetime.datetime.now().isoformat(timespec="seconds")


def _app_data_dir() -> str:
    d = os.path.join(tempfile.gettempdir(), "ZWCAD-AI-Chat")
    os.makedirs(d, exist_ok=True)
    return d


def _config_file_path() -> str:
    return os.path.join(_app_data_dir(), "config.json")


def _load_raw_config() -> dict[str, Any]:
    with _config_lock:
        path = _config_file_path()
        if not os.path.isfile(path):
            return {}
        try:
            with open(path, "r", encoding="utf-8") as f:
                data = json.load(f)
            return data if isinstance(data, dict) else {}
        except Exception:
            return {}


def _load_config() -> dict[str, str]:
    data = _load_raw_config()
    return {
        "provider": str(data.get("provider") or "gemini"),
        "model": _normalize_model(str(data.get("model") or "")),
    }


def _get_deepseek_api_key() -> str:
    env_key = (os.environ.get("DEEPSEEK_API_KEY") or "").strip()
    if env_key:
        return env_key
    data = _load_raw_config()
    return str(data.get("deepseek_api_key") or "").strip()


def _save_config(provider: str, model: str, deepseek_api_key: str | None = None) -> None:
    with _config_lock:
        path = _config_file_path()
        existing: dict[str, Any] = {}
        if os.path.isfile(path):
            try:
                with open(path, "r", encoding="utf-8") as f:
                    loaded = json.load(f)
                if isinstance(loaded, dict):
                    existing = loaded
            except Exception:
                pass
        tmp_path = f"{path}.tmp"
        existing["provider"] = provider.strip() or "gemini"
        existing["model"] = _normalize_model(model)
        existing["updated_at"] = _now_iso()
        if deepseek_api_key is not None and deepseek_api_key.strip():
            existing["deepseek_api_key"] = deepseek_api_key.strip()
        with open(tmp_path, "w", encoding="utf-8") as f:
            json.dump(existing, f, ensure_ascii=False, indent=2)
        os.replace(tmp_path, path)
    if deepseek_api_key is not None:
        with _models_cache_lock:
            _models_cache["providers"] = None


def _get_session_lock(path: str) -> threading.Lock:
    norm = os.path.normcase(os.path.abspath(path))
    with _session_locks_guard:
        lock = _session_locks.get(norm)
        if lock is None:
            lock = threading.Lock()
            _session_locks[norm] = lock
        return lock


def _make_doc_key(doc_path: str | None, doc_name: str | None) -> str:
    clean_path = (doc_path or "").strip()
    if clean_path:
        return os.path.normcase(clean_path)
    clean_name = (doc_name or "").strip()
    return clean_name or "default"


def _session_file_path(doc_path: str | None, doc_name: str | None) -> str:
    """Return session JSON path alongside the saved DWG, or in user's temp dir if unsaved."""
    clean_path = (doc_path or "").strip()
    clean_name = (doc_name or "").strip() or "Drawing1.dwg"

    if clean_path and os.path.isabs(clean_path):
        parent = os.path.dirname(clean_path)
        if os.path.isdir(parent):
            return f"{clean_path}.zwcad-chat.json"

    temp_dir = _app_data_dir()
    safe_name = re.sub(r"[^A-Za-z0-9._-]+", "_", os.path.basename(clean_name))
    return os.path.join(temp_dir, f"{safe_name}.zwcad-chat.json")


def _load_session_unlocked(path: str, doc_path: str | None, doc_name: str | None) -> dict[str, Any]:
    default_data: dict[str, Any] = {
        "doc_path": doc_path or "",
        "doc_name": doc_name or "",
        "updated_at": _now_iso(),
        "session_ids": {},
        "last_provider": "",
        "last_model": "",
        "messages": [],
    }
    if not os.path.isfile(path):
        return default_data
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
        if not isinstance(data, dict):
            return default_data
        data.setdefault("session_ids", {})
        data.setdefault("last_provider", "")
        data.setdefault("last_model", "")
        data.setdefault("messages", [])
        return data
    except Exception:
        return default_data


def _load_session(doc_path: str | None, doc_name: str | None) -> tuple[str, dict[str, Any]]:
    path = _session_file_path(doc_path, doc_name)
    with _get_session_lock(path):
        return path, _load_session_unlocked(path, doc_path, doc_name)


def _save_session_unlocked(path: str, data: dict[str, Any]) -> None:
    data["updated_at"] = _now_iso()
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp_path = f"{path}.tmp"
    with open(tmp_path, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False, indent=2)
    os.replace(tmp_path, path)


def _save_session(path: str, data: dict[str, Any]) -> None:
    with _get_session_lock(path):
        _save_session_unlocked(path, data)


def _format_history_context(messages: list[dict[str, Any]], max_turns: int = 12, max_chars: int = 10000) -> str:
    if not messages:
        return ""
    recent = messages[-max_turns:]
    lines: list[str] = []
    total = 0
    for msg in recent:
        role = "Usuario" if msg.get("role") == "user" else f"Assistente ({msg.get('provider', 'IA')})"
        text = str(msg.get("text", "")).strip()
        if len(text) > 1500:
            text = text[:1500] + "... [truncado]"
        entry = f"- {role}: {text}"
        if total + len(entry) > max_chars:
            break
        lines.append(entry)
        total += len(entry)
    if not lines:
        return ""
    return "Historico recente da conversa neste arquivo DWG:\n" + "\n".join(lines)


def _get_clean_workdir() -> str:
    """Return a clean empty directory so CLIs do not scan Program Files or large folders on startup."""
    workdir = os.path.join(_app_data_dir(), "workdir")
    os.makedirs(workdir, exist_ok=True)
    return workdir


def _ensure_mcp_config() -> str:
    """Return path to a lean mcp_config.json containing only the local zwcad server.py."""
    venv_py = os.path.join(BASE_DIR, ".venv", "Scripts", "python.exe")
    python_exe = venv_py if os.path.isfile(venv_py) else sys.executable
    server_py = os.path.join(BASE_DIR, "server.py")

    local_cfg = os.path.join(_app_data_dir(), "mcp_config.json")
    cfg = {
        "mcpServers": {
            "zwcad": {
                "command": python_exe,
                "args": [server_py],
            }
        }
    }

    with open(local_cfg, "w", encoding="utf-8") as f:
        json.dump(cfg, f, ensure_ascii=False, indent=2)
    return local_cfg


def _get_fresh_env() -> dict[str, str]:
    """Build an environment dict with up-to-date User/Machine PATH on Windows."""
    env = os.environ.copy()
    if sys.platform != "win32":
        return env

    parts: list[str] = []
    for root, subkey in (
        (winreg.HKEY_CURRENT_USER, r"Environment"),
        (winreg.HKEY_LOCAL_MACHINE, r"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"),
    ):
        try:
            with winreg.OpenKey(root, subkey) as key:
                val, _ = winreg.QueryValueEx(key, "Path")
                if val:
                    parts.append(os.path.expandvars(str(val)))
        except OSError:
            pass

    extra_dirs = [
        os.path.join(os.environ.get("LOCALAPPDATA", ""), "agy", "bin"),
        os.path.join(os.environ.get("APPDATA", ""), "npm"),
        os.path.join(os.environ.get("USERPROFILE", ""), ".local", "bin"),
        os.path.join(os.environ.get("USERPROFILE", ""), ".bun", "bin"),
        r"C:\Program Files\nodejs",
    ]
    current_path = env.get("PATH", "")
    combined = os.pathsep.join([p for p in [*parts, *extra_dirs, current_path] if p])
    seen: set[str] = set()
    deduped: list[str] = []
    for entry in combined.split(os.pathsep):
        norm = os.path.normcase(os.path.normpath(entry.strip())) if entry.strip() else ""
        if norm and norm not in seen:
            seen.add(norm)
            deduped.append(entry.strip())
    env["PATH"] = os.pathsep.join(deduped)
    return env


def _find_cmd(name: str, env: dict[str, str] | None = None) -> tuple[str | None, dict[str, str]]:
    search_env = env if env is not None else _get_fresh_env()
    path_str = search_env.get("PATH") or ""
    for ext in (".exe", ".ps1", ".cmd", ""):
        p = shutil.which(name + ext, path=path_str)
        if p:
            if p.lower().endswith(".cmd"):
                ps1 = p[:-4] + ".ps1"
                if os.path.isfile(ps1) and (
                    shutil.which("pwsh", path=path_str) or shutil.which("powershell", path=path_str)
                ):
                    return ps1, search_env
            return p, search_env
    return None, search_env


def _normalize_model(model: str | None) -> str:
    m = (model or "").strip()
    if not m or m.lower().startswith("auto"):
        return ""
    return m


def _discover_codex_models(fallback: list[str]) -> list[str]:
    cache_path = os.path.expanduser("~/.codex/models_cache.json")
    if not os.path.isfile(cache_path):
        return list(fallback)
    try:
        with open(cache_path, "r", encoding="utf-8") as f:
            data = json.load(f)
        raw_models = data.get("models") if isinstance(data, dict) else None
        if not isinstance(raw_models, list):
            return list(fallback)
        slugs: list[str] = []
        seen: set[str] = set()
        for entry in raw_models:
            if not isinstance(entry, dict):
                continue
            slug = str(entry.get("slug") or "").strip()
            visibility = str(entry.get("visibility") or "list").strip().lower()
            if slug and visibility == "list" and slug not in seen:
                seen.add(slug)
                slugs.append(slug)
        return slugs or list(fallback)
    except Exception:
        return list(fallback)


def _discover_opencode_models(env: dict[str, str]) -> list[str]:
    exe, run_env = _find_cmd("opencode", env)
    if not exe:
        return []
    creation_flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    try:
        if exe.lower().endswith(".ps1"):
            pwsh = (
                shutil.which("pwsh", path=run_env.get("PATH"))
                or shutil.which("powershell", path=run_env.get("PATH"))
                or "powershell"
            )
            ps_env = run_env.copy()
            ps_env["ZWCAD_CLI_EXE"] = exe
            cmd = [pwsh, "-NoProfile", "-Command", "& $env:ZWCAD_CLI_EXE models"]
            proc_env = ps_env
        else:
            cmd = [exe, "models"]
            proc_env = run_env
        res = subprocess.run(
            cmd,
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=4.0,
            creationflags=creation_flags,
            env=proc_env,
        )
        if res.returncode != 0:
            return []
        models: list[str] = []
        seen: set[str] = set()
        for raw in (res.stdout or "").splitlines():
            line = raw.strip()
            if line and "/" in line and " " not in line and line not in seen:
                seen.add(line)
                models.append(line)
        return models
    except Exception:
        return []


def _discover_gemini_models(base_models: list[str], opencode_models: list[str]) -> list[str]:
    models: list[str] = []
    seen: set[str] = set()
    for m in base_models:
        if m not in seen:
            seen.add(m)
            models.append(m)
    for full in opencode_models:
        if full.startswith("google/gemini-"):
            short = full[len("google/"):]
            if not short.endswith("-customtools") and short not in seen:
                seen.add(short)
                models.append(short)
    return models


def _discover_providers() -> dict[str, Any]:
    now = time.monotonic()
    with _models_cache_lock:
        cached = _models_cache.get("providers")
        if cached is not None and (now - float(_models_cache.get("ts", 0.0))) < _MODELS_CACHE_TTL_SEC:
            return {"providers": cached, "saved": _load_config()}

    env = _get_fresh_env()
    opencode_models = _discover_opencode_models(env)
    providers: list[dict[str, Any]] = []
    for item in PROVIDER_CATALOG:
        found = False
        for cmd_name in item["cmds"]:
            exe, _ = _find_cmd(cmd_name, env)
            if exe:
                found = True
                break
        pid = item["id"]
        requires_api_key = False
        if pid == "deepseek":
            has_dsh = found
            found = has_dsh or bool(_get_deepseek_api_key())
            requires_api_key = not has_dsh
            models = list(item["models"])
        elif pid == "codex":
            models = _discover_codex_models(item["models"])
        elif pid == "opencode":
            models = list(opencode_models)
        elif pid == "gemini":
            models = _discover_gemini_models(item["models"], opencode_models)
        else:
            models = list(item["models"])

        prov_entry: dict[str, Any] = {
            "id": pid,
            "name": item["name"],
            "available": found,
            "models": models,
            "default_model": item["default_model"],
        }
        if requires_api_key:
            prov_entry["requires_api_key"] = True
        providers.append(prov_entry)

    with _models_cache_lock:
        _models_cache["ts"] = time.monotonic()
        _models_cache["providers"] = providers

    return {"providers": providers, "saved": _load_config()}


def _build_ps1_command(
    exe: str,
    ps_args_expr: str,
    env: dict[str, str],
    full_prompt: str,
    clean_model: str,
    prompt_file_path: str,
) -> tuple[list[str], dict[str, str]]:
    """Build a PowerShell invocation without interpolating user text into the command string."""
    with open(prompt_file_path, "w", encoding="utf-8") as pf:
        pf.write(full_prompt)
    run_env = env.copy()
    run_env["ZWCAD_PROMPT_FILE"] = prompt_file_path
    run_env["ZWCAD_CLI_EXE"] = exe
    if clean_model:
        run_env["ZWCAD_CLI_MODEL"] = clean_model
    else:
        run_env.pop("ZWCAD_CLI_MODEL", None)

    pwsh = (
        shutil.which("pwsh", path=env.get("PATH"))
        or shutil.which("powershell", path=env.get("PATH"))
        or "powershell"
    )
    script = (
        "$p = Get-Content -Raw -Encoding UTF8 $env:ZWCAD_PROMPT_FILE; "
        f"& $env:ZWCAD_CLI_EXE {ps_args_expr}"
    )
    return [pwsh, "-NoProfile", "-Command", script], run_env


def _write_dsh_patch_file(patch_file_path: str, model: str) -> str:
    provider_route = "deepseek-official" if _get_deepseek_api_key() else "deepseek-account"
    selected_model = _normalize_model(model) or "deepseek-flash"
    safe_model = re.sub(r"[^A-Za-z0-9._:/-]+", "", selected_model) or "deepseek-flash"
    yaml_content = (
        "- id: authorization\n"
        "  disabled: false\n"
        "- id: credentials\n"
        "  disabled: false\n"
        "- id: deepseek-account\n"
        "  disabled: false\n"
        "  config:\n"
        "    desktopPlatform: win32\n"
        "- id: agent-default-model\n"
        '  name: "@deepseek-ai/dsh-agent-default-model"\n'
        "  config:\n"
        f"    provider: {provider_route}\n"
        f"    model: {safe_model}\n"
    )
    with open(patch_file_path, "w", encoding="utf-8") as f:
        f.write(yaml_content)
    return patch_file_path


def _build_cli_command(
    provider: str,
    prompt: str,
    full_prompt: str,
    session_data: dict[str, Any],
    model: str,
    env: dict[str, str],
    mcp_cfg: str,
    prompt_file_path: str,
    stream_json: bool = True,
    dsh_patch_file: str | None = None,
) -> tuple[list[str], dict[str, str], str, bool]:
    """Return (cmd, env, resolved_provider_cmd, used_resume)."""
    prov = provider.lower().strip()
    clean_model = _normalize_model(model)
    session_ids = session_data.setdefault("session_ids", {})
    last_provider = str(session_data.get("last_provider") or "").lower().strip()
    last_model = _normalize_model(str(session_data.get("last_model") or ""))

    if prov == "claude":
        exe, env = _find_cmd("claude", env)
        if not exe:
            raise RuntimeError("CLI 'claude' nao encontrado no PATH.")
        # Reset Claude resume session if switching provider or model so context/model stay consistent
        if last_provider and (last_provider != "claude" or last_model != clean_model):
            session_ids.pop("claude", None)
        existing_sid = session_ids.get("claude")
        base_args = [
            "--dangerously-skip-permissions",
            "--mcp-config",
            mcp_cfg,
            "--strict-mcp-config",
        ]
        if stream_json:
            base_args.extend(["--output-format", "stream-json", "--verbose", "--include-partial-messages"])
        if clean_model:
            base_args.extend(["--model", clean_model])
        if existing_sid:
            cmd = [exe, "-p", prompt, "--resume", existing_sid, *base_args]
            return cmd, env, "claude", True
        new_sid = str(uuid.uuid4())
        session_ids["claude"] = new_sid
        cmd = [exe, "-p", full_prompt, "--session-id", new_sid, *base_args]
        return cmd, env, "claude", False

    if prov in ("gemini", "agy", "antigravity"):
        exe, env = _find_cmd("agy", env)
        if exe:
            cmd = [exe, "-p", full_prompt, "--dangerously-skip-permissions"]
            if clean_model:
                cmd.extend(["--model", clean_model])
            return cmd, env, "agy", False

        exe, env = _find_cmd("gemini", env)
        if not exe:
            raise RuntimeError("CLI 'agy' ou 'gemini' nao encontrado no PATH.")
        if exe.lower().endswith(".ps1"):
            extra = " --output-format stream-json" if stream_json else ""
            model_expr = " $(if ($env:ZWCAD_CLI_MODEL) { @('--model', $env:ZWCAD_CLI_MODEL) } else { @() })"
            cmd, run_env = _build_ps1_command(
                exe,
                f"-p $p --yolo{extra}{model_expr}",
                env,
                full_prompt,
                clean_model,
                prompt_file_path,
            )
            return cmd, run_env, "gemini", False
        cmd = [exe, "-p", full_prompt, "--yolo"]
        if stream_json:
            cmd.extend(["--output-format", "stream-json"])
        if clean_model:
            cmd.extend(["--model", clean_model])
        return cmd, env, "gemini", False

    if prov == "codex":
        exe, env = _find_cmd("codex", env)
        if not exe:
            raise RuntimeError("CLI 'codex' nao encontrado no PATH.")
        json_flag = " --json" if stream_json else ""
        if exe.lower().endswith(".ps1"):
            model_expr = " $(if ($env:ZWCAD_CLI_MODEL) { @('--model', $env:ZWCAD_CLI_MODEL) } else { @() })"
            cmd, run_env = _build_ps1_command(
                exe,
                f"exec --full-auto --skip-git-repo-check{json_flag}{model_expr} $p",
                env,
                full_prompt,
                clean_model,
                prompt_file_path,
            )
            return cmd, run_env, "codex", False
        cmd = [exe, "exec", "--full-auto", "--skip-git-repo-check"]
        if stream_json:
            cmd.append("--json")
        if clean_model:
            cmd.extend(["--model", clean_model])
        cmd.append(full_prompt)
        return cmd, env, "codex", False

    if prov == "opencode":
        exe, env = _find_cmd("opencode", env)
        if not exe:
            raise RuntimeError("CLI 'opencode' nao encontrado no PATH.")
        if exe.lower().endswith(".ps1"):
            model_expr = " $(if ($env:ZWCAD_CLI_MODEL) { @('--model', $env:ZWCAD_CLI_MODEL) } else { @() })"
            cmd, run_env = _build_ps1_command(
                exe,
                f"run{model_expr} $p",
                env,
                full_prompt,
                clean_model,
                prompt_file_path,
            )
            return cmd, run_env, "opencode", False
        cmd = [exe, "run"]
        if clean_model:
            cmd.extend(["--model", clean_model])
        cmd.append(full_prompt)
        return cmd, env, "opencode", False

    if prov == "deepseek":
        exe, env = _find_cmd("dsh", env)
        if not exe:
            raise RuntimeError("CLI 'dsh' nao encontrado no PATH.")
        patch_path = dsh_patch_file or os.path.join(_app_data_dir(), f"dsh_patch_{uuid.uuid4().hex}.yml")
        _write_dsh_patch_file(patch_path, clean_model)
        if exe.lower().endswith(".ps1"):
            pwsh = (
                shutil.which("pwsh", path=env.get("PATH"))
                or shutil.which("powershell", path=env.get("PATH"))
                or "powershell"
            )
            run_env = env.copy()
            run_env["ZWCAD_CLI_EXE"] = exe
            run_env["ZWCAD_DSH_PATCH"] = patch_path
            cmd = [
                pwsh,
                "-NoProfile",
                "-Command",
                "& $env:ZWCAD_CLI_EXE --profile headless --patch $env:ZWCAD_DSH_PATCH --json --approval-policy never -",
            ]
            return cmd, run_env, "dsh", False
        cmd = [exe, "--profile", "headless", "--patch", patch_path, "--json", "--approval-policy", "never", "-"]
        return cmd, env, "dsh", False

    raise ValueError(f"Provedor desconhecido: {provider}")


def _parse_claude_stream_line(obj: dict[str, Any], state: dict[str, Any]) -> list[dict[str, Any]]:
    events: list[dict[str, Any]] = []
    ev_type = obj.get("type")

    if ev_type == "stream_event":
        inner = obj.get("event") or {}
        inner_type = inner.get("type")
        if inner_type == "content_block_start":
            cb = inner.get("content_block") or {}
            cb_type = cb.get("type")
            if cb_type == "tool_use":
                tool_name = str(cb.get("name") or "tool")
                state["active_tool_id"] = cb.get("id")
                state["active_tool_name"] = tool_name
                events.append({"type": "tool_start", "tool": tool_name, "args": ""})
        elif inner_type == "content_block_delta":
            delta = inner.get("delta") or {}
            d_type = delta.get("type")
            if d_type == "thinking_delta":
                txt = str(delta.get("thinking") or "")
                if txt:
                    events.append({"type": "thinking", "text": txt})
            elif d_type == "text_delta":
                txt = str(delta.get("text") or "")
                if txt:
                    state["saw_deltas"] = True
                    state["collected_text"].append(txt)
                    events.append({"type": "delta", "text": txt})
        elif inner_type == "content_block_stop":
            if state.get("active_tool_name"):
                events.append(
                    {
                        "type": "tool_end",
                        "tool": state.pop("active_tool_name"),
                        "ok": True,
                        "summary": "",
                    }
                )
                state.pop("active_tool_id", None)
    elif ev_type == "assistant":
        msg = obj.get("message") or {}
        for block in msg.get("content") or []:
            if not isinstance(block, dict):
                continue
            b_type = block.get("type")
            if b_type == "thinking" and not state.get("saw_deltas"):
                txt = str(block.get("thinking") or "")
                if txt:
                    events.append({"type": "thinking", "text": txt})
            elif b_type == "tool_use" and not state.get("saw_deltas"):
                tool_name = str(block.get("name") or "tool")
                args_str = json.dumps(block.get("input") or {}, ensure_ascii=False)
                if len(args_str) > 180:
                    args_str = args_str[:180] + "..."
                events.append({"type": "tool_start", "tool": tool_name, "args": args_str})
            elif b_type == "text" and not state.get("saw_deltas"):
                txt = str(block.get("text") or "")
                if txt:
                    state["collected_text"].append(txt)
                    events.append({"type": "delta", "text": txt})
    elif ev_type == "result":
        res_text = str(obj.get("result") or "")
        if res_text and not state.get("collected_text"):
            state["collected_text"].append(res_text)
            events.append({"type": "delta", "text": res_text})
        if obj.get("is_error") and res_text:
            events.append({"type": "error", "error": res_text})

    return events


def _parse_codex_stream_line(obj: dict[str, Any], state: dict[str, Any]) -> list[dict[str, Any]]:
    events: list[dict[str, Any]] = []
    ev_type = obj.get("type")
    item = obj.get("item") or {}
    item_type = item.get("type")

    if ev_type == "item.started":
        if item_type in ("mcp_tool_call", "command_execution"):
            name = str(item.get("tool") or item.get("command") or item_type)
            events.append({"type": "tool_start", "tool": name, "args": ""})
    elif ev_type == "item.completed":
        if item_type == "reasoning":
            txt = str(item.get("text") or "")
            if txt:
                events.append({"type": "thinking", "text": txt})
        elif item_type in ("mcp_tool_call", "command_execution"):
            name = str(item.get("tool") or item.get("command") or item_type)
            ok = item.get("status", "completed") != "failed"
            events.append({"type": "tool_end", "tool": name, "ok": ok, "summary": ""})
        elif item_type == "agent_message":
            txt = str(item.get("text") or "")
            if txt:
                state["collected_text"].append(txt)
                events.append({"type": "delta", "text": txt})
    elif ev_type == "error":
        msg = str(obj.get("message") or obj.get("error") or "Erro no Codex")
        events.append({"type": "error", "error": msg})
    return events


def _parse_gemini_stream_line(obj: dict[str, Any], state: dict[str, Any]) -> list[dict[str, Any]]:
    events: list[dict[str, Any]] = []
    ev_type = obj.get("type")
    if ev_type == "message" and obj.get("role") == "assistant":
        txt = str(obj.get("content") or "")
        if txt:
            state["collected_text"].append(txt)
            events.append({"type": "delta", "text": txt})
    elif ev_type == "tool_use":
        tool_name = str(obj.get("tool_name") or obj.get("name") or "tool")
        args_str = json.dumps(obj.get("parameters") or {}, ensure_ascii=False)
        if len(args_str) > 180:
            args_str = args_str[:180] + "..."
        events.append({"type": "tool_start", "tool": tool_name, "args": args_str})
    elif ev_type == "tool_result":
        tool_name = str(obj.get("tool_name") or obj.get("name") or "tool")
        ok = obj.get("status", "success") != "error"
        events.append({"type": "tool_end", "tool": tool_name, "ok": ok, "summary": ""})
    elif ev_type == "error":
        events.append({"type": "error", "error": str(obj.get("message") or obj.get("error") or "Erro no Gemini")})
    return events


def _parse_dsh_stream_line(obj: dict[str, Any], state: dict[str, Any]) -> list[dict[str, Any]]:
    """Parse NDJSON events emitted by `dsh --profile headless --json`."""
    events: list[dict[str, Any]] = []
    ev_type = str(obj.get("type") or obj.get("event") or "").lower()

    if ev_type in ("thinking", "reasoning", "thinking_delta", "reasoning_delta"):
        txt = str(obj.get("text") or obj.get("delta") or obj.get("content") or obj.get("thinking") or "")
        if txt:
            events.append({"type": "thinking", "text": txt})
    elif ev_type in ("tool_call", "tool_start", "tool_use", "function_call"):
        tool_name = str(obj.get("tool") or obj.get("name") or obj.get("tool_name") or "tool")
        raw_args = obj.get("args") or obj.get("arguments") or obj.get("input") or obj.get("parameters") or ""
        args_str = raw_args if isinstance(raw_args, str) else json.dumps(raw_args, ensure_ascii=False)
        if len(args_str) > 180:
            args_str = args_str[:180] + "..."
        events.append({"type": "tool_start", "tool": tool_name, "args": args_str})
    elif ev_type in ("tool_result", "tool_end", "function_result"):
        tool_name = str(obj.get("tool") or obj.get("name") or obj.get("tool_name") or "tool")
        ok = bool(obj.get("ok", obj.get("status", "ok") not in ("error", "failed")))
        summary = str(obj.get("summary") or obj.get("output") or obj.get("result") or "")[:180]
        events.append({"type": "tool_end", "tool": tool_name, "ok": ok, "summary": summary})
    elif ev_type in ("text", "delta", "text_delta", "content_delta", "assistant_delta"):
        txt = str(obj.get("text") or obj.get("delta") or obj.get("content") or "")
        if txt:
            state["saw_deltas"] = True
            state["collected_text"].append(txt)
            events.append({"type": "delta", "text": txt})
    elif ev_type in ("message", "assistant", "final", "result", "done", "completed"):
        txt = str(obj.get("text") or obj.get("content") or obj.get("message") or obj.get("result") or obj.get("output") or "")
        if txt and not state.get("saw_deltas"):
            state["collected_text"].append(txt)
            events.append({"type": "delta", "text": txt})
    elif ev_type == "turn_end":
        reason = obj.get("reason") or {}
        if isinstance(reason, dict) and reason.get("kind") == "error":
            err_obj = reason.get("error") or {}
            msg = str(err_obj.get("message") or err_obj.get("code") or "Erro no DeepSeek Harness (dsh)")
            events.append({"type": "error", "error": msg})
    elif ev_type == "error":
        msg = str(obj.get("error") or obj.get("message") or "Erro no DeepSeek Harness (dsh)")
        events.append({"type": "error", "error": msg})
    return events


def _terminate_proc(proc: subprocess.Popen[str] | None) -> None:
    if proc is None or proc.poll() is not None:
        return
    try:
        proc.terminate()
        try:
            proc.wait(timeout=2.0)
        except subprocess.TimeoutExpired:
            proc.kill()
    except Exception:
        pass


def _get_zwcad_tools() -> tuple[list[dict[str, Any]], dict[str, Any]]:
    """Extract all registered MCP tools from server.py as OpenAI-compatible function schemas."""
    import server  # lazy import so ZWCAD COM/MCP is loaded only when needed

    raw_tools = getattr(getattr(server.mcp, "_tool_manager", None), "_tools", {}) or {}
    schemas: list[dict[str, Any]] = []
    fn_map: dict[str, Any] = {}
    for name, tool in raw_tools.items():
        params = getattr(tool, "parameters", None)
        if not isinstance(params, dict):
            params = {"type": "object", "properties": {}}
        schemas.append(
            {
                "type": "function",
                "function": {
                    "name": name,
                    "description": str(getattr(tool, "description", "") or "")[:1024],
                    "parameters": params,
                },
            }
        )
        fn_map[name] = tool.fn
    return schemas, fn_map


def _run_deepseek_harness(
    prompt: str,
    doc_context: str,
    session_file: str,
    session_data: dict[str, Any],
    model: str,
    run_state: dict[str, Any],
    out_q: queue.Queue[dict[str, Any] | None],
) -> None:
    """Native DeepSeek OpenAI-compatible agent loop with ZWCAD MCP tool calling and SSE streaming."""
    api_key = _get_deepseek_api_key()
    if not api_key:
        raise RuntimeError(
            "Chave DEEPSEEK_API_KEY nao configurada. Defina a variavel de ambiente DEEPSEEK_API_KEY "
            "ou salve via POST /config com {\"provider\": \"deepseek\", \"deepseek_api_key\": \"sk-...\"}."
        )

    base_url = (os.environ.get("DEEPSEEK_BASE_URL") or "https://api.deepseek.com").rstrip("/")
    endpoint = f"{base_url}/chat/completions" if base_url.endswith("/v1") else f"{base_url}/v1/chat/completions"
    model_id = _normalize_model(model) or "deepseek-chat"

    tools_schema, tool_map = _get_zwcad_tools()
    out_q.put({"type": "status", "text": f"DeepSeek ({model_id}) conectado ({len(tools_schema)} ferramentas ZWCAD)..."})

    sys_content = f"{SYSTEM_HINT}\n\n[Contexto ZWCAD: {doc_context}]"
    messages: list[dict[str, Any]] = [{"role": "system", "content": sys_content}]

    # Include recent history excluding the current user message if already appended
    hist = list(session_data.get("messages", []))
    if hist and hist[-1].get("role") == "user" and str(hist[-1].get("text", "")).strip() == prompt:
        hist = hist[:-1]
    for msg in hist[-12:]:
        role = "user" if msg.get("role") == "user" else "assistant"
        txt = str(msg.get("text", "")).strip()
        if txt:
            messages.append({"role": role, "content": txt[:2000]})
    messages.append({"role": "user", "content": prompt})

    max_rounds = 20
    all_reply_parts: list[str] = []

    for _round in range(max_rounds):
        if run_state["cancelled"]:
            out_q.put({"type": "error", "error": "Requisicao cancelada pelo usuario."})
            return

        body = {
            "model": model_id,
            "messages": messages,
            "tools": tools_schema,
            "stream": True,
        }
        req = urllib.request.Request(
            endpoint,
            data=json.dumps(body, ensure_ascii=False).encode("utf-8"),
            headers={
                "Content-Type": "application/json; charset=utf-8",
                "Authorization": f"Bearer {api_key}",
            },
            method="POST",
        )

        round_content_parts: list[str] = []
        round_reasoning_parts: list[str] = []
        tool_calls_acc: dict[int, dict[str, str]] = {}

        try:
            with urllib.request.urlopen(req, timeout=120.0) as resp:
                for raw_line in resp:
                    if run_state["cancelled"]:
                        out_q.put({"type": "error", "error": "Requisicao cancelada pelo usuario."})
                        return
                    line = raw_line.decode("utf-8", errors="replace").strip()
                    if not line or not line.startswith("data:"):
                        continue
                    payload_str = line[5:].strip()
                    if payload_str == "[DONE]":
                        break
                    try:
                        chunk = json.loads(payload_str)
                    except json.JSONDecodeError:
                        continue
                    choices = chunk.get("choices") or []
                    if not choices:
                        continue
                    delta = choices[0].get("delta") or {}

                    rc = delta.get("reasoning_content")
                    if rc:
                        rc_str = str(rc)
                        round_reasoning_parts.append(rc_str)
                        out_q.put({"type": "thinking", "text": rc_str})

                    content = delta.get("content")
                    if content:
                        c_str = str(content)
                        round_content_parts.append(c_str)
                        all_reply_parts.append(c_str)
                        out_q.put({"type": "delta", "text": c_str})

                    for tc in delta.get("tool_calls") or []:
                        idx = int(tc.get("index", 0))
                        entry = tool_calls_acc.setdefault(idx, {"id": "", "name": "", "arguments": ""})
                        if tc.get("id"):
                            entry["id"] = str(tc["id"])
                        fn_obj = tc.get("function") or {}
                        if fn_obj.get("name"):
                            entry["name"] += str(fn_obj["name"])
                        if fn_obj.get("arguments"):
                            entry["arguments"] += str(fn_obj["arguments"])
        except urllib.error.HTTPError as exc:
            err_body = exc.read().decode("utf-8", errors="replace")
            raise RuntimeError(f"Erro HTTP {exc.code} na API DeepSeek: {err_body}") from exc

        round_content = "".join(round_content_parts)
        round_reasoning = "".join(round_reasoning_parts)

        if not tool_calls_acc:
            break

        ordered = [tool_calls_acc[k] for k in sorted(tool_calls_acc.keys())]
        assistant_msg: dict[str, Any] = {
            "role": "assistant",
            "content": round_content or "",
            "tool_calls": [
                {
                    "id": tc["id"] or f"call_{uuid.uuid4().hex[:8]}",
                    "type": "function",
                    "function": {"name": tc["name"], "arguments": tc["arguments"] or "{}"},
                }
                for tc in ordered
            ],
        }
        if round_reasoning:
            assistant_msg["reasoning_content"] = round_reasoning
        messages.append(assistant_msg)

        for idx_i, tc in enumerate(ordered):
            if run_state["cancelled"]:
                out_q.put({"type": "error", "error": "Requisicao cancelada pelo usuario."})
                return
            t_name = tc["name"]
            raw_args = tc["arguments"] or "{}"
            call_id = assistant_msg["tool_calls"][idx_i]["id"]
            out_q.put({"type": "tool_start", "tool": t_name, "args": raw_args[:180]})
            try:
                parsed_args = json.loads(raw_args) if raw_args.strip() else {}
                if not isinstance(parsed_args, dict):
                    raise ValueError("Argumentos da tool devem ser um objeto JSON.")
                fn = tool_map.get(t_name)
                if fn is None:
                    raise ValueError(f"Ferramenta desconhecida: {t_name}")
                tool_res = fn(**parsed_args)
                res_str = json.dumps(tool_res, ensure_ascii=False, default=str)
                out_q.put({"type": "tool_end", "tool": t_name, "ok": True, "summary": res_str[:180]})
            except Exception as exc:
                res_str = json.dumps({"error": str(exc)}, ensure_ascii=False)
                out_q.put({"type": "tool_end", "tool": t_name, "ok": False, "summary": str(exc)[:180]})
            messages.append({"role": "tool", "tool_call_id": call_id, "content": res_str})

    final_reply = "".join(all_reply_parts).strip() or "(Sem resposta)"
    with _get_session_lock(session_file):
        latest = _load_session_unlocked(session_file, session_data.get("doc_path"), session_data.get("doc_name"))
        latest["doc_path"] = session_data.get("doc_path", "")
        latest["doc_name"] = session_data.get("doc_name", "")
        latest["last_provider"] = "deepseek"
        latest["last_model"] = model_id
        latest["messages"].append(
            {
                "role": "assistant",
                "provider": "deepseek",
                "model": model_id,
                "text": final_reply,
                "ts": _now_iso(),
            }
        )
        _save_session_unlocked(session_file, latest)

    _save_config("deepseek", model_id)
    out_q.put({"type": "done", "reply": final_reply, "provider": "deepseek", "model": model_id})


def _stream_cli_execution(
    provider: str,
    prompt: str,
    doc_context: str,
    session_file: str,
    session_data: dict[str, Any],
    doc_key: str,
    model: str = "",
    timeout_sec: float = 600.0,
) -> queue.Queue[dict[str, Any] | None]:
    """Run CLI in background threads and push normalized events to a Queue (terminated by None)."""
    out_q: queue.Queue[dict[str, Any] | None] = queue.Queue()
    run_state: dict[str, Any] = {"proc": None, "cancelled": False, "event_queue": out_q}
    with _active_runs_lock:
        old = _active_runs.get(doc_key)
        if old:
            old["cancelled"] = True
            _terminate_proc(old.get("proc"))
        _active_runs[doc_key] = run_state

    def _worker() -> None:
        prompt_file = os.path.join(_app_data_dir(), f"prompt_{uuid.uuid4().hex}.txt")
        dsh_patch_file = os.path.join(_app_data_dir(), f"dsh_patch_{uuid.uuid4().hex}.yml")
        try:
            env = _get_fresh_env()
            if provider.lower().strip() == "deepseek":
                dsh_exe, _ = _find_cmd("dsh", env)
                if not dsh_exe:
                    _run_deepseek_harness(
                        prompt=prompt,
                        doc_context=doc_context,
                        session_file=session_file,
                        session_data=session_data,
                        model=model,
                        run_state=run_state,
                        out_q=out_q,
                    )
                    return

            history_ctx = _format_history_context(session_data.get("messages", []))
            parts = [SYSTEM_HINT, f"[Contexto ZWCAD: {doc_context}]"]
            if history_ctx:
                parts.append(history_ctx)
            clean_model = _normalize_model(model)
            if provider.lower().strip() == "deepseek" and clean_model:
                parts.append(f"[Modelo preferido: {clean_model}]")
            parts.append(f"Pedido atual do usuario: {prompt}")
            full_prompt = "\n\n".join(parts)

            mcp_cfg = _ensure_mcp_config()
            workdir = _get_clean_workdir()

            out_q.put({"type": "status", "text": f"Iniciando {provider}..."})

            cmd, run_env, resolved_cmd, used_resume = _build_cli_command(
                provider,
                prompt,
                full_prompt,
                session_data,
                clean_model,
                env,
                mcp_cfg,
                prompt_file,
                stream_json=True,
                dsh_patch_file=dsh_patch_file,
            )

            creation_flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)

            def _run_once(
                run_cmd: list[str],
                c_env: dict[str, str],
                use_json_parser: bool,
                stdin_text: str | None = None,
            ) -> tuple[int, str, str]:
                proc = subprocess.Popen(
                    run_cmd,
                    stdin=subprocess.PIPE if stdin_text is not None else subprocess.DEVNULL,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    encoding="utf-8",
                    errors="replace",
                    bufsize=1,
                    creationflags=creation_flags,
                    cwd=workdir,
                    env=c_env,
                )
                run_state["proc"] = proc
                if stdin_text is not None and proc.stdin is not None:
                    try:
                        proc.stdin.write(stdin_text)
                        proc.stdin.close()
                    except OSError:
                        pass

                parser_state: dict[str, Any] = {"collected_text": [], "saw_deltas": False}
                stderr_lines: list[str] = []

                def _read_stderr() -> None:
                    assert proc.stderr is not None
                    for line in proc.stderr:
                        s = line.rstrip("\r\n")
                        if s:
                            stderr_lines.append(s)

                t_err = threading.Thread(target=_read_stderr, daemon=True)
                t_err.start()

                assert proc.stdout is not None
                for raw_line in proc.stdout:
                    if run_state["cancelled"]:
                        _terminate_proc(proc)
                        break
                    line = raw_line.rstrip("\r\n")
                    if not line:
                        continue
                    if use_json_parser and line.lstrip().startswith("{"):
                        try:
                            obj = json.loads(line)
                            if resolved_cmd == "claude":
                                evs = _parse_claude_stream_line(obj, parser_state)
                            elif resolved_cmd == "codex":
                                evs = _parse_codex_stream_line(obj, parser_state)
                            elif resolved_cmd == "gemini":
                                evs = _parse_gemini_stream_line(obj, parser_state)
                            elif resolved_cmd == "dsh":
                                evs = _parse_dsh_stream_line(obj, parser_state)
                            else:
                                evs = []
                            for ev in evs:
                                out_q.put(ev)
                            continue
                        except json.JSONDecodeError:
                            pass
                    parser_state["collected_text"].append(line + "\n")
                    out_q.put({"type": "delta", "text": line + "\n"})

                try:
                    rc = proc.wait(timeout=timeout_sec)
                except subprocess.TimeoutExpired:
                    _terminate_proc(proc)
                    t_err.join(timeout=1.0)
                    raise TimeoutError(f"Tempo limite ({int(timeout_sec)}s) excedido ao executar {provider}.")
                t_err.join(timeout=2.0)
                return rc, "".join(parser_state["collected_text"]).strip(), "\n".join(stderr_lines).strip()

            stdin_payload = full_prompt if resolved_cmd == "dsh" else None
            rc, out_text, err_text = _run_once(
                cmd,
                run_env,
                resolved_cmd in ("claude", "codex", "gemini", "dsh"),
                stdin_text=stdin_payload,
            )

            # Retry if claude --resume failed (expired/missing session)
            if not run_state["cancelled"] and resolved_cmd == "claude" and rc != 0 and used_resume:
                out_q.put({"type": "status", "text": "Sessao anterior expirada, reiniciando com historico..."})
                session_data.setdefault("session_ids", {}).pop("claude", None)
                cmd, run_env, resolved_cmd, _ = _build_cli_command(
                    provider, prompt, full_prompt, session_data, clean_model, env, mcp_cfg, prompt_file, stream_json=True
                )
                rc, out_text, err_text = _run_once(cmd, run_env, True)

            # Retry gemini without --output-format stream-json if the installed CLI rejects the flag
            if (
                not run_state["cancelled"]
                and resolved_cmd == "gemini"
                and rc != 0
                and not out_text
                and ("output-format" in err_text or "unknown" in err_text.lower())
            ):
                cmd, run_env, resolved_cmd, _ = _build_cli_command(
                    provider, prompt, full_prompt, session_data, clean_model, env, mcp_cfg, prompt_file, stream_json=False
                )
                rc, out_text, err_text = _run_once(cmd, run_env, False)

            if run_state["cancelled"]:
                out_q.put({"type": "error", "error": "Requisicao cancelada pelo usuario."})
                return

            if rc != 0 and not out_text:
                raise RuntimeError(err_text or f"Falha ao executar {provider} (codigo {rc}).")

            final_reply = out_text or err_text or "(Sem resposta)"
            if rc != 0 and err_text and err_text not in final_reply:
                final_reply = f"{final_reply}\n\n[Aviso stderr]: {err_text}"

            with _get_session_lock(session_file):
                latest = _load_session_unlocked(session_file, session_data.get("doc_path"), session_data.get("doc_name"))
                latest["doc_path"] = session_data.get("doc_path", "")
                latest["doc_name"] = session_data.get("doc_name", "")
                latest["session_ids"] = session_data.get("session_ids", {})
                latest["last_provider"] = provider
                latest["last_model"] = clean_model
                latest["messages"].append(
                    {
                        "role": "assistant",
                        "provider": provider,
                        "model": clean_model,
                        "text": final_reply,
                        "ts": _now_iso(),
                    }
                )
                _save_session_unlocked(session_file, latest)

            _save_config(provider, clean_model)
            out_q.put({"type": "done", "reply": final_reply, "provider": provider, "model": clean_model})
        except Exception as exc:
            out_q.put({"type": "error", "error": str(exc)})
        finally:
            for tmp_f in (prompt_file, dsh_patch_file):
                try:
                    if os.path.isfile(tmp_f):
                        os.remove(tmp_f)
                except OSError:
                    pass
            with _active_runs_lock:
                if _active_runs.get(doc_key) is run_state:
                    _active_runs.pop(doc_key, None)
            out_q.put(None)

    threading.Thread(target=_worker, daemon=True).start()
    return out_q


class ChatHandler(http.server.BaseHTTPRequestHandler):
    def log_message(self, format: str, *args: Any) -> None:
        pass

    def _send_json(self, code: int, data: Any) -> None:
        body = json.dumps(data, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _read_json_body(self) -> dict[str, Any] | None:
        try:
            length = int(self.headers.get("Content-Length", "0"))
            raw = self.rfile.read(length).decode("utf-8") if length > 0 else ""
            req = json.loads(raw) if raw else {}
            return req if isinstance(req, dict) else {}
        except Exception as exc:
            self._send_json(400, {"error": f"JSON invalido: {exc}"})
            return None

    def do_GET(self) -> None:
        parsed = urllib.parse.urlparse(self.path)
        route = parsed.path.rstrip("/")
        if route == "/health":
            self._send_json(200, {"ok": True, "port": PORT, "version": VERSION})
        elif route == "/providers":
            self._send_json(200, _discover_providers())
        elif route == "/history":
            qs = urllib.parse.parse_qs(parsed.query)
            doc_path = (qs.get("doc_path") or [""])[0]
            doc_name = (qs.get("doc_name") or [""])[0]
            session_file, data = _load_session(doc_path, doc_name)
            self._send_json(
                200,
                {
                    "session_file": session_file,
                    "doc_path": data.get("doc_path", ""),
                    "doc_name": data.get("doc_name", ""),
                    "messages": data.get("messages", []),
                },
            )
        else:
            self._send_json(404, {"error": "Not found"})

    def do_POST(self) -> None:
        route = urllib.parse.urlparse(self.path).path.rstrip("/")
        req = self._read_json_body()
        if req is None:
            return

        if route == "/config":
            provider = str(req.get("provider", "gemini"))
            model = str(req.get("model", ""))
            ds_key = req.get("deepseek_api_key")
            if ds_key is None and provider.lower().strip() == "deepseek":
                ds_key = req.get("api_key")
            _save_config(provider, model, deepseek_api_key=str(ds_key) if ds_key is not None else None)
            self._send_json(200, {"saved": True, "provider": provider, "model": _normalize_model(model)})
            return

        if route == "/clear":
            doc_path = str(req.get("doc_path", ""))
            doc_name = str(req.get("doc_name", ""))
            session_file = _session_file_path(doc_path, doc_name)
            with _get_session_lock(session_file):
                data = _load_session_unlocked(session_file, doc_path, doc_name)
                data["messages"] = []
                data["session_ids"] = {}
                _save_session_unlocked(session_file, data)
            self._send_json(200, {"cleared": True, "session_file": session_file})
            return

        if route == "/cancel":
            doc_key = _make_doc_key(str(req.get("doc_key") or req.get("doc_path") or ""), str(req.get("doc_name", "")))
            cancelled = False
            with _active_runs_lock:
                targets = [_active_runs[doc_key]] if doc_key in _active_runs else list(_active_runs.values())
                for run in targets:
                    run["cancelled"] = True
                    _terminate_proc(run.get("proc"))
                    cancelled = True
            self._send_json(200, {"cancelled": cancelled})
            return

        if route == "/tool_event":
            doc_key = str(req.get("doc_key") or "").strip()
            event = {
                "type": str(req.get("type") or "tool_start"),
                "tool": str(req.get("tool") or ""),
                "args": str(req.get("args") or ""),
                "ok": bool(req.get("ok", True)),
                "summary": str(req.get("summary") or ""),
            }
            with _active_runs_lock:
                if doc_key and doc_key in _active_runs:
                    q = _active_runs[doc_key].get("event_queue")
                    if q is not None:
                        q.put(event)
                else:
                    for run in _active_runs.values():
                        q = run.get("event_queue")
                        if q is not None:
                            q.put(event)
            self._send_json(200, {"ok": True})
            return

        if route not in ("/chat", "/chat/stream"):
            self._send_json(404, {"error": "Not found"})
            return

        provider = str(req.get("provider", "gemini"))
        model = _normalize_model(str(req.get("model", "")))
        prompt = str(req.get("prompt", "")).strip()
        doc_ctx = str(req.get("context", ""))
        doc_path = str(req.get("doc_path", ""))
        doc_name = str(req.get("doc_name", ""))
        doc_key = _make_doc_key(doc_path, doc_name)

        if not prompt:
            self._send_json(400, {"error": "Prompt vazio."})
            return

        session_file = _session_file_path(doc_path, doc_name)
        with _get_session_lock(session_file):
            session_data = _load_session_unlocked(session_file, doc_path, doc_name)
            session_data["doc_path"] = doc_path
            session_data["doc_name"] = doc_name
            session_data["messages"].append({"role": "user", "text": prompt, "ts": _now_iso()})
            _save_session_unlocked(session_file, session_data)

        event_q = _stream_cli_execution(
            provider=provider,
            prompt=prompt,
            doc_context=doc_ctx,
            session_file=session_file,
            session_data=session_data,
            doc_key=doc_key,
            model=model,
        )

        if route == "/chat/stream":
            self.send_response(200)
            self.send_header("Content-Type", "application/x-ndjson; charset=utf-8")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("X-Accel-Buffering", "no")
            self.end_headers()

            try:
                while True:
                    try:
                        ev = event_q.get(timeout=15.0)
                    except queue.Empty:
                        # Keep-alive heartbeat so the client knows the backend is alive
                        line = json.dumps({"type": "status", "text": "Processando..."}, ensure_ascii=False) + "\n"
                        self.wfile.write(line.encode("utf-8"))
                        self.wfile.flush()
                        continue
                    if ev is None:
                        break
                    line = json.dumps(ev, ensure_ascii=False) + "\n"
                    self.wfile.write(line.encode("utf-8"))
                    self.wfile.flush()
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, OSError):
                with _active_runs_lock:
                    run = _active_runs.get(doc_key)
                    if run is not None:
                        run["cancelled"] = True
                        _terminate_proc(run.get("proc"))
            return

        # Legacy synchronous POST /chat
        final_reply = ""
        err_msg = ""
        while True:
            ev = event_q.get()
            if ev is None:
                break
            if ev.get("type") == "done":
                final_reply = str(ev.get("reply") or "")
            elif ev.get("type") == "error":
                err_msg = str(ev.get("error") or "Erro desconhecido.")

        if err_msg and not final_reply:
            self._send_json(500, {"error": err_msg})
        else:
            self._send_json(200, {"reply": final_reply, "provider": provider, "model": model, "session_file": session_file})


class ReusableThreadingHTTPServer(http.server.ThreadingHTTPServer):
    allow_reuse_address = True
    daemon_threads = True


def main() -> None:
    srv = ReusableThreadingHTTPServer(("127.0.0.1", PORT), ChatHandler)
    print(f"[zwcad-chat-backend] Listening on http://127.0.0.1:{PORT}/ (v{VERSION})")
    srv.serve_forever()


if __name__ == "__main__":
    main()
