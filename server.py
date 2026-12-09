"""CAD AI Chat for ZWCAD — Real-time MCP server for ZWCAD 2025 via in-process .NET Bridge (with COM fallback)."""

from __future__ import annotations

import http.client
import json
import math
import os
import socket
import threading
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor, TimeoutError as FuturesTimeoutError
from typing import Any, Callable

import pythoncom
import pywintypes
import win32com.client
from mcp.server.mcpserver import MCPServer

mcp = MCPServer("zwcad-2025")

BRIDGE_URL = "http://127.0.0.1:18432"
CHAT_BACKEND_URL = "http://127.0.0.1:18434"
BRIDGE_DLL = os.path.join(
    os.path.dirname(os.path.abspath(__file__)),
    "bridge",
    "bin",
    "Release",
    "net48",
    "ZwcadMcpBridge.dll",
)

_com_executor = ThreadPoolExecutor(max_workers=1, thread_name_prefix="zwcad-com")
_com_initialized = False
_cached_app: Any = None

PROG_IDS = ("ZWCAD.Application.2025", "ZWCAD.Application")
_RETRYABLE_COM_HRESULTS = {
    -2147418111,  # RPC_E_CALL_REJECTED (0x80010001)
    -2147417846,  # RPC_E_SERVERCALL_RETRYLATER (0x8001010A)
}
_DISCONNECTED_COM_HRESULTS = {
    -2147417848,  # RPC_E_DISCONNECTED (0x80010108)
    -2147023174,  # RPC_S_SERVER_UNAVAILABLE (0x800706BA)
}


def _emit_tool_event(
    event_type: str,
    tool_name: str,
    args: str = "",
    ok: bool = True,
    summary: str = "",
) -> None:
    """Best-effort non-blocking notification to chat_backend.py so UI shows MCP tool progress."""
    payload = json.dumps(
        {
            "type": event_type,
            "tool": tool_name,
            "args": args[:180],
            "ok": ok,
            "summary": summary[:180],
        },
        ensure_ascii=False,
    ).encode("utf-8")

    def _send() -> None:
        try:
            req = urllib.request.Request(
                f"{CHAT_BACKEND_URL}/tool_event",
                data=payload,
                headers={"Content-Type": "application/json; charset=utf-8"},
                method="POST",
            )
            with urllib.request.urlopen(req, timeout=0.5):
                pass
        except Exception:
            pass

    threading.Thread(target=_send, daemon=True).start()


def _run_tool(tool_name: str, args_dict: dict[str, Any], fn: Callable[[], Any]) -> Any:
    args_str = json.dumps(args_dict, ensure_ascii=False) if args_dict else ""
    _emit_tool_event("tool_start", tool_name, args=args_str)
    try:
        res = fn()
        _emit_tool_event("tool_end", tool_name, ok=True)
        return res
    except Exception as exc:
        _emit_tool_event("tool_end", tool_name, ok=False, summary=str(exc))
        raise


def _bridge_call(
    route: str,
    payload: dict[str, Any] | None = None,
    timeout: float = 20.0,
    retries: int = 2,
) -> Any | None:
    """Call the in-process ZWCAD .NET bridge with retry/backoff. Returns None if unreachable."""
    url = f"{BRIDGE_URL}{route}"
    data = json.dumps(payload or {}).encode("utf-8")
    last_exc: Exception | None = None

    for attempt in range(retries + 1):
        req = urllib.request.Request(
            url,
            data=data,
            headers={"Content-Type": "application/json; charset=utf-8"},
            method="POST",
        )
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                return json.loads(resp.read().decode("utf-8"))
        except urllib.error.HTTPError as exc:
            err_body = exc.read().decode("utf-8", errors="replace")
            if exc.code == 503 and attempt < retries:
                time.sleep(0.25 * (attempt + 1))
                last_exc = exc
                continue
            try:
                err_json = json.loads(err_body)
                raise RuntimeError(f"Erro no ZWCAD Bridge: {err_json.get('error', err_body)}") from exc
            except json.JSONDecodeError:
                raise RuntimeError(f"Erro HTTP {exc.code} no ZWCAD Bridge: {err_body}") from exc
        except (
            urllib.error.URLError,
            TimeoutError,
            socket.timeout,
            ConnectionResetError,
            ConnectionAbortedError,
            http.client.HTTPException,
            OSError,
        ) as exc:
            last_exc = exc
            if attempt < retries:
                time.sleep(0.25 * (attempt + 1))
                continue
            return None

    if last_exc is not None:
        return None
    return None


def _run_com(fn: Callable[..., Any], *args: Any, timeout: float = 30.0, retries: int = 3, **kwargs: Any) -> Any:
    """Run a COM operation on the dedicated single-threaded STA worker with timeout and busy-retry."""
    global _cached_app

    def _task() -> Any:
        global _com_initialized
        if not _com_initialized:
            pythoncom.CoInitialize()
            _com_initialized = True
        return fn(*args, **kwargs)

    for attempt in range(retries + 1):
        fut = _com_executor.submit(_task)
        try:
            return fut.result(timeout=timeout)
        except FuturesTimeoutError as exc:
            raise TimeoutError(
                f"Operacao COM no ZWCAD excedeu {int(timeout)}s (verifique se ha algum dialogo modal aberto no ZWCAD)."
            ) from exc
        except pywintypes.com_error as exc:
            hr = exc.hresult
            if hr in _DISCONNECTED_COM_HRESULTS:
                _cached_app = None
            if hr in _RETRYABLE_COM_HRESULTS and attempt < retries:
                time.sleep(0.2 * (2**attempt))
                continue
            raise


def _pt3d(pt: list[float]) -> win32com.client.VARIANT:
    x = float(pt[0])
    y = float(pt[1])
    z = float(pt[2]) if len(pt) > 2 else 0.0
    return win32com.client.VARIANT(pythoncom.VT_ARRAY | pythoncom.VT_R8, [x, y, z])


def _pts2d_flat(pts: list[list[float]]) -> win32com.client.VARIANT:
    flat: list[float] = []
    for pt in pts:
        flat.append(float(pt[0]))
        flat.append(float(pt[1]))
    return win32com.client.VARIANT(pythoncom.VT_ARRAY | pythoncom.VT_R8, flat)


def _is_app_alive(app: Any) -> bool:
    if app is None:
        return False
    try:
        _ = app.Name
        return True
    except Exception:
        return False


def _get_app(launch_if_needed: bool = False, visible: bool = True) -> Any:
    global _cached_app
    if _is_app_alive(_cached_app):
        return _cached_app

    _cached_app = None
    last_err: Exception | None = None
    for prog_id in PROG_IDS:
        try:
            _cached_app = win32com.client.GetActiveObject(prog_id)
            return _cached_app
        except Exception as exc:
            last_err = exc

    if launch_if_needed:
        for prog_id in PROG_IDS:
            try:
                app = win32com.client.Dispatch(prog_id)
                app.Visible = visible
                _cached_app = app
                return _cached_app
            except Exception as exc:
                last_err = exc

    raise RuntimeError(
        "Nao foi possivel conectar ao ZWCAD 2025. "
        f"No ZWCAD aberto, execute o comando NETLOAD e carregue: {BRIDGE_DLL} "
        f"(Detalhe COM: {last_err})"
    )


def _get_doc(launch_if_needed: bool = False) -> tuple[Any, Any]:
    app = _get_app(launch_if_needed=launch_if_needed)
    try:
        doc = app.ActiveDocument
    except Exception as exc:
        raise RuntimeError(f"Nenhum documento ativo no ZWCAD: {exc}") from exc
    return app, doc


def _apply_layer(entity: Any, doc: Any, layer: str | None) -> None:
    if not layer:
        return
    try:
        doc.Layers.Item(layer)
    except Exception:
        doc.Layers.Add(layer)
    entity.Layer = layer


def _entity_summary(ent: Any) -> dict[str, Any]:
    info: dict[str, Any] = {
        "handle": getattr(ent, "Handle", None),
        "type": getattr(ent, "ObjectName", None),
        "layer": getattr(ent, "Layer", None),
    }
    obj_name = info["type"] or ""
    try:
        if obj_name == "AcDbLine":
            info["start"] = list(ent.StartPoint)
            info["end"] = list(ent.EndPoint)
            info["length"] = round(float(ent.Length), 6)
        elif obj_name == "AcDbCircle":
            info["center"] = list(ent.Center)
            info["radius"] = round(float(ent.Radius), 6)
        elif obj_name == "AcDbArc":
            info["center"] = list(ent.Center)
            info["radius"] = round(float(ent.Radius), 6)
            info["start_angle_deg"] = round(math.degrees(float(ent.StartAngle)), 4)
            info["end_angle_deg"] = round(math.degrees(float(ent.EndAngle)), 4)
        elif obj_name in ("AcDbPolyline", "AcDb2dPolyline"):
            coords = list(ent.Coordinates)
            info["vertices"] = [[coords[i], coords[i + 1]] for i in range(0, len(coords) - 1, 2)]
            info["closed"] = bool(ent.Closed)
            info["length"] = round(float(ent.Length), 6)
        elif obj_name in ("AcDbText", "AcDbMText"):
            info["text"] = ent.TextString
            info["position"] = list(ent.InsertionPoint)
            info["height"] = round(float(ent.Height), 6)
        elif obj_name == "AcDbBlockReference":
            info["name"] = ent.EffectiveName if hasattr(ent, "EffectiveName") else ent.Name
            info["position"] = list(ent.InsertionPoint)
            info["rotation_deg"] = round(math.degrees(float(ent.Rotation)), 4)
    except Exception as exc:
        info["_summary_warning"] = str(exc)
    return info


@mcp.tool()
def zwcad_connect(launch_if_needed: bool = False, visible: bool = True) -> dict[str, Any]:
    """Connect to the running ZWCAD 2025 instance (prefers the in-process .NET bridge)."""

    def _exec():
        res = _bridge_call("/connect")
        if res is not None:
            return res

        def _impl():
            app = _get_app(launch_if_needed=launch_if_needed, visible=visible)
            doc = app.ActiveDocument if app.Documents.Count > 0 else None
            return {
                "connected": True,
                "mode": "com",
                "name": app.Name,
                "version": app.Version,
                "visible": bool(app.Visible),
                "documents_count": int(app.Documents.Count),
                "active_document": doc.Name if doc else None,
                "active_document_path": doc.FullName if doc else None,
                "modelspace_count": int(doc.ModelSpace.Count) if doc else 0,
                "active_layer": doc.ActiveLayer.Name if doc else None,
            }

        return _run_com(_impl)

    return _run_tool("zwcad_connect", {"launch_if_needed": launch_if_needed}, _exec)


@mcp.tool()
def zwcad_list_documents() -> list[dict[str, Any]]:
    """List all open documents in ZWCAD 2025."""

    def _exec():
        res = _bridge_call("/list_documents")
        if res is not None:
            return res

        def _impl():
            app = _get_app()
            active_name = app.ActiveDocument.Name if app.Documents.Count > 0 else None
            docs = []
            for i in range(app.Documents.Count):
                d = app.Documents.Item(i)
                docs.append(
                    {
                        "name": d.Name,
                        "full_name": d.FullName,
                        "saved": bool(d.Saved),
                        "active": d.Name == active_name,
                    }
                )
            return docs

        return _run_com(_impl)

    return _run_tool("zwcad_list_documents", {}, _exec)


@mcp.tool()
def zwcad_open_document(path: str) -> dict[str, Any]:
    """Open an existing DWG/DXF file in ZWCAD 2025."""

    def _exec():
        res = _bridge_call("/open_document", {"path": path}, timeout=60.0)
        if res is not None:
            return res

        def _impl():
            app = _get_app(launch_if_needed=True)
            doc = app.Documents.Open(path)
            return {"name": doc.Name, "full_name": doc.FullName, "modelspace_count": int(doc.ModelSpace.Count)}

        return _run_com(_impl, timeout=60.0)

    return _run_tool("zwcad_open_document", {"path": path}, _exec)


@mcp.tool()
def zwcad_new_document() -> dict[str, Any]:
    """Create a new drawing in ZWCAD 2025."""

    def _exec():
        res = _bridge_call("/new_document")
        if res is not None:
            return res

        def _impl():
            app = _get_app(launch_if_needed=True)
            doc = app.Documents.Add()
            return {"name": doc.Name, "active_layer": doc.ActiveLayer.Name}

        return _run_com(_impl)

    return _run_tool("zwcad_new_document", {}, _exec)


@mcp.tool()
def zwcad_save_document(path: str | None = None) -> dict[str, Any]:
    """Save the active drawing (or SaveAs if path is provided)."""

    def _exec():
        res = _bridge_call("/save_document", {"path": path}, timeout=45.0)
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            if path:
                doc.SaveAs(path)
            else:
                doc.Save()
            return {"saved": True, "name": doc.Name, "full_name": doc.FullName}

        return _run_com(_impl, timeout=45.0)

    return _run_tool("zwcad_save_document", {"path": path}, _exec)


@mcp.tool()
def zwcad_list_layers() -> list[dict[str, Any]]:
    """List all layers in the active ZWCAD 2025 drawing."""

    def _exec():
        res = _bridge_call("/list_layers")
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            active = doc.ActiveLayer.Name
            layers = []
            for i in range(doc.Layers.Count):
                lyr = doc.Layers.Item(i)
                layers.append(
                    {
                        "name": lyr.Name,
                        "color": int(lyr.Color),
                        "layer_on": bool(lyr.LayerOn),
                        "freeze": bool(lyr.Freeze),
                        "lock": bool(lyr.Lock),
                        "linetype": lyr.Linetype,
                        "current": lyr.Name == active,
                    }
                )
            return layers

        return _run_com(_impl)

    return _run_tool("zwcad_list_layers", {}, _exec)


@mcp.tool()
def zwcad_set_layer(name: str, color: int | None = None, create_if_missing: bool = True) -> dict[str, Any]:
    """Set (and optionally create/color) the active layer in ZWCAD 2025."""

    def _exec():
        res = _bridge_call("/set_layer", {"name": name, "color": color, "create_if_missing": create_if_missing})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            try:
                lyr = doc.Layers.Item(name)
            except Exception:
                if not create_if_missing:
                    raise ValueError(f"Layer '{name}' nao encontrado.")
                lyr = doc.Layers.Add(name)
            if color is not None:
                lyr.Color = int(color)
            doc.ActiveLayer = lyr
            return {"name": lyr.Name, "color": int(lyr.Color), "current": True}

        return _run_com(_impl)

    return _run_tool("zwcad_set_layer", {"name": name, "color": color}, _exec)


@mcp.tool()
def zwcad_manage_layer(
    name: str,
    on: bool | None = None,
    freeze: bool | None = None,
    lock: bool | None = None,
    color: int | None = None,
    linetype: str | None = None,
    lineweight: float | str | None = None,
    plot: bool | None = None,
    description: str | None = None,
    delete: bool = False,
) -> dict[str, Any]:
    """Manage layer properties (on/off, freeze/thaw, lock/unlock, color, linetype, lineweight, plot, description, or delete)."""

    def _exec():
        payload = {
            "name": name,
            "on": on,
            "freeze": freeze,
            "lock": lock,
            "color": color,
            "linetype": linetype,
            "lineweight": lineweight,
            "plot": plot,
            "description": description,
            "delete": delete,
        }
        res = _bridge_call("/manage_layer", payload)
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            lyr = doc.Layers.Item(name)
            if delete:
                lyr.Delete()
                return {"name": name, "deleted": True}
            if on is not None:
                lyr.LayerOn = bool(on)
            if freeze is not None:
                lyr.Freeze = bool(freeze)
            if lock is not None:
                lyr.Lock = bool(lock)
            if color is not None:
                lyr.Color = int(color)
            if linetype is not None:
                lyr.Linetype = linetype
            if plot is not None and hasattr(lyr, "Plottable"):
                lyr.Plottable = bool(plot)
            if description is not None and hasattr(lyr, "Description"):
                lyr.Description = description
            return {
                "name": lyr.Name,
                "layer_on": bool(lyr.LayerOn),
                "freeze": bool(lyr.Freeze),
                "lock": bool(lyr.Lock),
                "color": int(lyr.Color),
                "linetype": lyr.Linetype,
            }

        return _run_com(_impl)

    return _run_tool("zwcad_manage_layer", {"name": name, "delete": delete}, _exec)


@mcp.tool()
def zwcad_query_entities(
    layer: str | None = None,
    entity_type: str | None = None,
    limit: int = 100,
) -> dict[str, Any]:
    """Query entities in ModelSpace with optional layer and ObjectName filters."""

    def _exec():
        res = _bridge_call("/query_entities", {"layer": layer, "entity_type": entity_type, "limit": limit}, timeout=45.0)
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ms = doc.ModelSpace
            total = int(ms.Count)
            results = []
            for i in range(total):
                ent = ms.Item(i)
                if layer and getattr(ent, "Layer", None) != layer:
                    continue
                if entity_type and getattr(ent, "ObjectName", None) != entity_type:
                    continue
                results.append(_entity_summary(ent))
                if len(results) >= limit:
                    break
            return {"total_in_modelspace": total, "returned": len(results), "entities": results}

        return _run_com(_impl, timeout=45.0)

    return _run_tool("zwcad_query_entities", {"layer": layer, "entity_type": entity_type, "limit": limit}, _exec)


@mcp.tool()
def zwcad_draw_line(
    start: list[float],
    end: list[float],
    layer: str | None = None,
) -> dict[str, Any]:
    """Draw a 2D/3D line in ModelSpace in real time."""

    def _exec():
        res = _bridge_call("/draw_line", {"start": start, "end": end, "layer": layer})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ent = doc.ModelSpace.AddLine(_pt3d(start), _pt3d(end))
            _apply_layer(ent, doc, layer)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_draw_line", {"start": start, "end": end, "layer": layer}, _exec)


@mcp.tool()
def zwcad_draw_polyline(
    points: list[list[float]],
    closed: bool = False,
    layer: str | None = None,
) -> dict[str, Any]:
    """Draw a lightweight 2D polyline in ModelSpace in real time."""

    def _exec():
        res = _bridge_call("/draw_polyline", {"points": points, "closed": closed, "layer": layer})
        if res is not None:
            return res

        def _impl():
            if len(points) < 2:
                raise ValueError("Polilinha precisa de pelo menos 2 pontos.")
            _, doc = _get_doc()
            ent = doc.ModelSpace.AddLightWeightPolyline(_pts2d_flat(points))
            ent.Closed = bool(closed)
            _apply_layer(ent, doc, layer)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_draw_polyline", {"points_count": len(points), "closed": closed, "layer": layer}, _exec)


@mcp.tool()
def zwcad_draw_circle(
    center: list[float],
    radius: float,
    layer: str | None = None,
) -> dict[str, Any]:
    """Draw a circle in ModelSpace in real time."""

    def _exec():
        res = _bridge_call("/draw_circle", {"center": center, "radius": radius, "layer": layer})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ent = doc.ModelSpace.AddCircle(_pt3d(center), float(radius))
            _apply_layer(ent, doc, layer)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_draw_circle", {"center": center, "radius": radius, "layer": layer}, _exec)


@mcp.tool()
def zwcad_draw_arc(
    center: list[float],
    radius: float,
    start_angle_deg: float,
    end_angle_deg: float,
    layer: str | None = None,
) -> dict[str, Any]:
    """Draw an arc in ModelSpace in real time (angles in degrees)."""

    def _exec():
        res = _bridge_call(
            "/draw_arc",
            {
                "center": center,
                "radius": radius,
                "start_angle_deg": start_angle_deg,
                "end_angle_deg": end_angle_deg,
                "layer": layer,
            },
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ent = doc.ModelSpace.AddArc(
                _pt3d(center),
                float(radius),
                math.radians(float(start_angle_deg)),
                math.radians(float(end_angle_deg)),
            )
            _apply_layer(ent, doc, layer)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_draw_arc", {"center": center, "radius": radius}, _exec)


@mcp.tool()
def zwcad_draw_ellipse(
    center: list[float],
    major_axis: list[float],
    radius_ratio: float,
    layer: str | None = None,
) -> dict[str, Any]:
    """Draw an ellipse in ModelSpace (major_axis is a relative vector from center)."""

    def _exec():
        res = _bridge_call(
            "/draw_ellipse",
            {"center": center, "major_axis": major_axis, "radius_ratio": radius_ratio, "layer": layer},
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ent = doc.ModelSpace.AddEllipse(_pt3d(center), _pt3d(major_axis), float(radius_ratio))
            _apply_layer(ent, doc, layer)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_draw_ellipse", {"center": center, "radius_ratio": radius_ratio}, _exec)


@mcp.tool()
def zwcad_draw_spline(
    points: list[list[float]],
    closed: bool = False,
    layer: str | None = None,
) -> dict[str, Any]:
    """Draw a spline through fit points in ModelSpace."""

    def _exec():
        res = _bridge_call("/draw_spline", {"points": points, "closed": closed, "layer": layer})
        if res is not None:
            return res
        raise RuntimeError("zwcad_draw_spline requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_draw_spline", {"points_count": len(points), "closed": closed}, _exec)


@mcp.tool()
def zwcad_draw_text(
    text: str,
    position: list[float],
    height: float = 0.25,
    rotation_deg: float = 0.0,
    layer: str | None = None,
) -> dict[str, Any]:
    """Draw single-line text in ModelSpace in real time."""

    def _exec():
        res = _bridge_call(
            "/draw_text",
            {"text": text, "position": position, "height": height, "rotation_deg": rotation_deg, "layer": layer},
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ent = doc.ModelSpace.AddText(text, _pt3d(position), float(height))
            if rotation_deg:
                ent.Rotation = math.radians(float(rotation_deg))
            _apply_layer(ent, doc, layer)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_draw_text", {"text": text[:40], "position": position}, _exec)


@mcp.tool()
def zwcad_draw_mtext(
    text: str,
    position: list[float],
    width: float = 10.0,
    height: float = 0.25,
    rotation_deg: float = 0.0,
    layer: str | None = None,
) -> dict[str, Any]:
    """Draw multi-line text (MText) in ModelSpace in real time."""

    def _exec():
        res = _bridge_call(
            "/draw_mtext",
            {
                "text": text,
                "position": position,
                "width": width,
                "height": height,
                "rotation_deg": rotation_deg,
                "layer": layer,
            },
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ent = doc.ModelSpace.AddMText(_pt3d(position), float(width), text)
            ent.Height = float(height)
            if rotation_deg:
                ent.Rotation = math.radians(float(rotation_deg))
            _apply_layer(ent, doc, layer)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_draw_mtext", {"text": text[:40], "position": position}, _exec)


@mcp.tool()
def zwcad_draw_hatch(
    boundary_handles: list[str],
    pattern: str = "ANSI31",
    scale: float = 1.0,
    angle_deg: float = 0.0,
    layer: str | None = None,
) -> dict[str, Any]:
    """Create a Hatch entity from closed boundary entity handles."""

    def _exec():
        res = _bridge_call(
            "/draw_hatch",
            {
                "boundary_handles": boundary_handles,
                "pattern": pattern,
                "scale": scale,
                "angle_deg": angle_deg,
                "layer": layer,
            },
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_draw_hatch requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_draw_hatch", {"pattern": pattern, "handles": len(boundary_handles)}, _exec)


@mcp.tool()
def zwcad_draw_dimension(
    dim_type: str,
    p1: list[float],
    p2: list[float],
    text_position: list[float],
    center: list[float] | None = None,
    layer: str | None = None,
) -> dict[str, Any]:
    """Create a dimension ('linear', 'aligned', 'radial', 'diameter', or 'angular')."""

    def _exec():
        res = _bridge_call(
            "/draw_dimension",
            {
                "dim_type": dim_type,
                "p1": p1,
                "p2": p2,
                "text_position": text_position,
                "center": center,
                "layer": layer,
            },
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_draw_dimension requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_draw_dimension", {"dim_type": dim_type}, _exec)


@mcp.tool()
def zwcad_insert_block(
    block_name_or_path: str,
    position: list[float],
    scale: list[float] | None = None,
    rotation_deg: float = 0.0,
    layer: str | None = None,
) -> dict[str, Any]:
    """Insert a block (by block name or external DWG path) into ModelSpace."""

    def _exec():
        res = _bridge_call(
            "/insert_block",
            {
                "block_name_or_path": block_name_or_path,
                "position": position,
                "scale": scale,
                "rotation_deg": rotation_deg,
                "layer": layer,
            },
            timeout=30.0,
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            sx, sy, sz = (
                (float(scale[0]), float(scale[1]), float(scale[2]))
                if scale and len(scale) >= 3
                else ((float(scale[0]), float(scale[1]), 1.0) if scale and len(scale) == 2 else (1.0, 1.0, 1.0))
            )
            ent = doc.ModelSpace.InsertBlock(
                _pt3d(position),
                block_name_or_path,
                sx,
                sy,
                sz,
                math.radians(float(rotation_deg)),
            )
            _apply_layer(ent, doc, layer)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl, timeout=30.0)

    return _run_tool("zwcad_insert_block", {"block": block_name_or_path, "position": position}, _exec)


@mcp.tool()
def zwcad_modify_entity(
    handle: str,
    layer: str | None = None,
    color: int | None = None,
    linetype: str | None = None,
    lineweight: float | str | None = None,
    linetype_scale: float | None = None,
    text: str | None = None,
    radius: float | None = None,
) -> dict[str, Any]:
    """Modify properties of an existing entity by handle (layer, color, linetype, lineweight, linetype_scale, text, radius)."""

    def _exec():
        res = _bridge_call(
            "/modify_entity",
            {
                "handle": handle,
                "layer": layer,
                "color": color,
                "linetype": linetype,
                "lineweight": lineweight,
                "linetype_scale": linetype_scale,
                "text": text,
                "radius": radius,
            },
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ent = doc.HandleToObject(handle)
            if layer is not None:
                _apply_layer(ent, doc, layer)
            if color is not None:
                ent.Color = int(color)
            if linetype is not None:
                ent.Linetype = linetype
            if linetype_scale is not None and hasattr(ent, "LinetypeScale"):
                ent.LinetypeScale = float(linetype_scale)
            if text is not None and hasattr(ent, "TextString"):
                ent.TextString = text
            if radius is not None and hasattr(ent, "Radius"):
                ent.Radius = float(radius)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_modify_entity", {"handle": handle}, _exec)


@mcp.tool()
def zwcad_transform_entities(
    handles: list[str],
    operation: str,
    base_point: list[float],
    to_point: list[float] | None = None,
    angle_deg: float | None = None,
    scale_factor: float | None = None,
    mirror_end: list[float] | None = None,
    copy: bool = False,
) -> dict[str, Any]:
    """Transform entities ('move', 'rotate', 'scale', 'mirror') by handles."""

    def _exec():
        res = _bridge_call(
            "/transform_entities",
            {
                "handles": handles,
                "operation": operation,
                "base_point": base_point,
                "to_point": to_point,
                "angle_deg": angle_deg,
                "scale_factor": scale_factor,
                "mirror_end": mirror_end,
                "copy": copy,
            },
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            op = operation.lower().strip()
            transformed = []
            for h in handles:
                ent = doc.HandleToObject(h)
                target = ent.Copy() if (copy and op != "mirror") else ent
                if op == "move":
                    if to_point is None:
                        raise ValueError("to_point obrigatorio para move.")
                    target.Move(_pt3d(base_point), _pt3d(to_point))
                elif op == "rotate":
                    if angle_deg is None:
                        raise ValueError("angle_deg obrigatorio para rotate.")
                    target.Rotate(_pt3d(base_point), math.radians(float(angle_deg)))
                elif op == "scale":
                    if scale_factor is None:
                        raise ValueError("scale_factor obrigatorio para scale.")
                    target.ScaleEntity(_pt3d(base_point), float(scale_factor))
                elif op == "mirror":
                    if mirror_end is None:
                        raise ValueError("mirror_end obrigatorio para mirror.")
                    mirrored = ent.Mirror(_pt3d(base_point), _pt3d(mirror_end))
                    if not copy:
                        ent.Delete()
                    target = mirrored
                else:
                    raise ValueError(f"Operacao desconhecida: {operation}")
                target.Update()
                transformed.append(getattr(target, "Handle", h))
            return {"operation": op, "handles": transformed}

        return _run_com(_impl)

    return _run_tool("zwcad_transform_entities", {"operation": operation, "count": len(handles)}, _exec)


@mcp.tool()
def zwcad_copy_entities(
    handles: list[str],
    from_point: list[float],
    to_point: list[float],
) -> dict[str, Any]:
    """Copy entities by handles with a displacement from from_point to to_point."""

    def _exec():
        res = _bridge_call("/copy_entities", {"handles": handles, "from_point": from_point, "to_point": to_point})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            created = []
            for h in handles:
                ent = doc.HandleToObject(h)
                dup = ent.Copy()
                dup.Move(_pt3d(from_point), _pt3d(to_point))
                dup.Update()
                created.append(_entity_summary(dup))
            return {"copied": len(created), "entities": created}

        return _run_com(_impl)

    return _run_tool("zwcad_copy_entities", {"count": len(handles)}, _exec)


@mcp.tool()
def zwcad_offset_entity(handle: str, distance: float) -> dict[str, Any]:
    """Offset a curve entity (line, polyline, circle, arc) by distance."""

    def _exec():
        res = _bridge_call("/offset_entity", {"handle": handle, "distance": distance})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ent = doc.HandleToObject(handle)
            objs = ent.Offset(float(distance))
            return {"created": [_entity_summary(o) for o in objs]}

        return _run_com(_impl)

    return _run_tool("zwcad_offset_entity", {"handle": handle, "distance": distance}, _exec)


@mcp.tool()
def zwcad_explode_entity(handle: str) -> dict[str, Any]:
    """Explode a composite entity (block reference, polyline, etc.) by handle."""

    def _exec():
        res = _bridge_call("/explode_entity", {"handle": handle})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ent = doc.HandleToObject(handle)
            objs = ent.Explode()
            return {"exploded": handle, "created": [_entity_summary(o) for o in objs]}

        return _run_com(_impl)

    return _run_tool("zwcad_explode_entity", {"handle": handle}, _exec)


@mcp.tool()
def zwcad_delete_entities(handles: list[str]) -> dict[str, Any]:
    """Delete entities from the active drawing by their COM Handle."""

    def _exec():
        res = _bridge_call("/delete_entities", {"handles": handles})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            deleted = []
            errors = []
            for h in handles:
                try:
                    ent = doc.HandleToObject(h)
                    ent.Delete()
                    deleted.append(h)
                except Exception as exc:
                    errors.append({"handle": h, "error": str(exc)})
            return {"deleted": deleted, "errors": errors}

        return _run_com(_impl)

    return _run_tool("zwcad_delete_entities", {"count": len(handles)}, _exec)


@mcp.tool()
def zwcad_get_selection() -> dict[str, Any]:
    """Get entities currently selected in the active ZWCAD viewport."""

    def _exec():
        res = _bridge_call("/get_selection")
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ss = doc.PickfirstSelectionSet
            entities = [_entity_summary(ss.Item(i)) for i in range(int(ss.Count))]
            return {"count": len(entities), "entities": entities}

        return _run_com(_impl)

    return _run_tool("zwcad_get_selection", {}, _exec)


@mcp.tool()
def zwcad_set_selection(handles: list[str]) -> dict[str, Any]:
    """Set the active ZWCAD pickfirst selection to the given entity handles."""

    def _exec():
        res = _bridge_call("/set_selection", {"handles": handles})
        if res is not None:
            return res
        raise RuntimeError("zwcad_set_selection requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_set_selection", {"count": len(handles)}, _exec)


@mcp.tool()
def zwcad_get_entity_properties(handle: str) -> dict[str, Any]:
    """Get detailed properties of an entity by its handle."""

    def _exec():
        res = _bridge_call("/get_entity_properties", {"handle": handle})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            ent = doc.HandleToObject(handle)
            info = _entity_summary(ent)
            for attr in ("Color", "Linetype", "Lineweight", "Area", "Length"):
                try:
                    if hasattr(ent, attr):
                        info[attr.lower()] = getattr(ent, attr)
                except Exception:
                    pass
            return info

        return _run_com(_impl)

    return _run_tool("zwcad_get_entity_properties", {"handle": handle}, _exec)


@mcp.tool()
def zwcad_measure_entities(
    handles: list[str] | None = None,
    p1: list[float] | None = None,
    p2: list[float] | None = None,
) -> dict[str, Any]:
    """Measure distance between two points (p1, p2) and/or total length/area/bounds of entities."""

    def _exec():
        res = _bridge_call("/measure_entities", {"handles": handles, "p1": p1, "p2": p2})
        if res is not None:
            return res

        def _impl():
            result: dict[str, Any] = {}
            if p1 is not None and p2 is not None:
                dx = float(p2[0]) - float(p1[0])
                dy = float(p2[1]) - float(p1[1])
                dz = (float(p2[2]) if len(p2) > 2 else 0.0) - (float(p1[2]) if len(p1) > 2 else 0.0)
                result["distance"] = round(math.sqrt(dx * dx + dy * dy + dz * dz), 6)
            if handles:
                _, doc = _get_doc()
                total_len = 0.0
                total_area = 0.0
                for h in handles:
                    ent = doc.HandleToObject(h)
                    if hasattr(ent, "Length"):
                        total_len += float(ent.Length)
                    if hasattr(ent, "Area"):
                        total_area += float(ent.Area)
                result["total_length"] = round(total_len, 6)
                result["total_area"] = round(total_area, 6)
            return result

        return _run_com(_impl)

    return _run_tool("zwcad_measure_entities", {"handles": len(handles or [])}, _exec)


@mcp.tool()
def zwcad_list_blocks() -> dict[str, Any]:
    """List block definitions in the active drawing."""

    def _exec():
        res = _bridge_call("/list_blocks")
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            blocks = []
            for i in range(int(doc.Blocks.Count)):
                blk = doc.Blocks.Item(i)
                blocks.append(
                    {
                        "name": blk.Name,
                        "count": int(blk.Count),
                        "is_layout": bool(getattr(blk, "IsLayout", False)),
                        "is_xref": bool(getattr(blk, "IsXRef", False)),
                    }
                )
            return {"blocks": blocks}

        return _run_com(_impl)

    return _run_tool("zwcad_list_blocks", {}, _exec)


@mcp.tool()
def zwcad_get_drawing_info() -> dict[str, Any]:
    """Get active drawing metadata (units, layers, extents, layouts, modelspace count)."""

    def _exec():
        res = _bridge_call("/get_drawing_info")
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            layouts = [doc.Layouts.Item(i).Name for i in range(int(doc.Layouts.Count))]
            return {
                "name": doc.Name,
                "full_name": doc.FullName,
                "saved": bool(doc.Saved),
                "active_layer": doc.ActiveLayer.Name,
                "modelspace_count": int(doc.ModelSpace.Count),
                "layouts": layouts,
            }

        return _run_com(_impl)

    return _run_tool("zwcad_get_drawing_info", {}, _exec)


@mcp.tool()
def zwcad_send_command(command: str) -> dict[str, Any]:
    """Send a command or AutoLISP expression to the ZWCAD 2025 command line."""

    def _exec():
        res = _bridge_call("/send_command", {"command": command})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            cmd = command if command.endswith(("\n", " ")) else command + "\n"
            doc.SendCommand(cmd)
            return {"sent": command}

        return _run_com(_impl)

    return _run_tool("zwcad_send_command", {"command": command[:60]}, _exec)


@mcp.tool()
def zwcad_zoom_extents() -> dict[str, Any]:
    """Zoom to extents in the active ZWCAD 2025 viewport."""

    def _exec():
        res = _bridge_call("/zoom_extents")
        if res is not None:
            return res

        def _impl():
            app = _get_app()
            app.ZoomExtents()
            return {"zoomed": "extents"}

        return _run_com(_impl)

    return _run_tool("zwcad_zoom_extents", {}, _exec)


@mcp.tool()
def zwcad_zoom_entities(
    handles: list[str] | None = None,
    min_point: list[float] | None = None,
    max_point: list[float] | None = None,
) -> dict[str, Any]:
    """Zoom viewport to specific entity handles or a bounding window (min_point, max_point)."""

    def _exec():
        res = _bridge_call(
            "/zoom_entities",
            {"handles": handles, "min_point": min_point, "max_point": max_point},
        )
        if res is not None:
            return res

        def _impl():
            app = _get_app()
            if min_point is not None and max_point is not None:
                app.ZoomWindow(_pt3d(min_point), _pt3d(max_point))
                return {"zoomed": "window"}
            app.ZoomExtents()
            return {"zoomed": "extents"}

        return _run_com(_impl)

    return _run_tool("zwcad_zoom_entities", {"handles": len(handles or [])}, _exec)


@mcp.tool()
def zwcad_undo(steps: int = 1) -> dict[str, Any]:
    """Undo the last N operations in the active drawing."""

    def _exec():
        res = _bridge_call("/undo", {"steps": steps})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            n = max(1, int(steps))
            doc.SendCommand(f"_.UNDO {n}\n")
            return {"undone": n, "mode": "com"}

        return _run_com(_impl)

    return _run_tool("zwcad_undo", {"steps": steps}, _exec)


@mcp.tool()
def zwcad_redo(steps: int = 1) -> dict[str, Any]:
    """Redo the last N undone operations in the active drawing."""

    def _exec():
        res = _bridge_call("/redo", {"steps": steps})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            n = max(1, int(steps))
            doc.SendCommand(f"_.MREDO {n}\n")
            return {"redone": n, "mode": "com"}

        return _run_com(_impl)

    return _run_tool("zwcad_redo", {"steps": steps}, _exec)


@mcp.tool()
def zwcad_purge() -> dict[str, Any]:
    """Purge unused blocks, layers, linetypes, and styles from the active drawing."""

    def _exec():
        res = _bridge_call("/purge", timeout=30.0)
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            doc.PurgeAll()
            return {"purged": True, "mode": "com"}

        return _run_com(_impl, timeout=30.0)

    return _run_tool("zwcad_purge", {}, _exec)


@mcp.tool()
def zwcad_list_lisps(include_support_paths: bool = True) -> dict[str, Any]:
    """Discover LISP files (.lsp/.fas/.vlx) configured in ZWCAD Startup Suite, APPLOAD history, and Support Paths, including defined (defun c:...) commands."""

    def _exec():
        res = _bridge_call("/list_lisps", {"include_support_paths": include_support_paths}, timeout=30.0)
        if res is not None:
            return res
        raise RuntimeError("zwcad_list_lisps requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_list_lisps", {"include_support_paths": include_support_paths}, _exec)


@mcp.tool()
def zwcad_load_lisp(path: str) -> dict[str, Any]:
    """Load a .lsp, .fas, or .vlx file into the active ZWCAD 2025 drawing."""

    def _exec():
        res = _bridge_call("/load_lisp", {"path": path})
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            escaped = path.replace("\\", "/")
            doc.SendStringToExecute(f'(load "{escaped}")\n', True, False, False)
            return {"loaded": path, "mode": "com"}

        return _run_com(_impl)

    return _run_tool("zwcad_load_lisp", {"path": path}, _exec)


@mcp.tool()
def zwcad_run_lisp(
    expression: str,
    inputs: list[str] | None = None,
    timeout_sec: float = 10.0,
) -> dict[str, Any]:
    """Execute an AutoLISP expression (e.g. '(c:placadebase)' or '(+ 1 2)') in ZWCAD 2025 and capture its return value or error."""

    def _exec():
        res = _bridge_call(
            "/run_lisp",
            {"expression": expression, "inputs": inputs or [], "timeout_sec": timeout_sec},
            timeout=max(15.0, timeout_sec + 5.0),
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            cmd = expression if expression.endswith(("\n", " ")) else expression + "\n"
            if inputs:
                cmd += "\n".join(inputs) + "\n"
            doc.SendStringToExecute(cmd, True, False, False)
            return {"sent": expression, "mode": "com"}

        return _run_com(_impl)

    return _run_tool("zwcad_run_lisp", {"expression": expression[:60]}, _exec)


def _pts3d_flat(pts: list[list[float]]) -> win32com.client.VARIANT:
    flat: list[float] = []
    for pt in pts:
        flat.append(float(pt[0]))
        flat.append(float(pt[1]))
        flat.append(float(pt[2]) if len(pt) > 2 else 0.0)
    return win32com.client.VARIANT(pythoncom.VT_ARRAY | pythoncom.VT_R8, flat)


@mcp.tool()
def zwcad_draw_3dpolyline(
    points: list[list[float]],
    closed: bool = False,
    layer: str | None = None,
    color: int | None = None,
) -> dict[str, Any]:
    """Draw a 3D polyline (unifilar 3D) in ModelSpace from [x, y, z] points."""

    def _exec():
        res = _bridge_call(
            "/draw_3dpolyline",
            {"points": points, "closed": closed, "layer": layer, "color": color},
        )
        if res is not None:
            return res

        def _impl():
            if len(points) < 2:
                raise ValueError("Polilinha 3D precisa de pelo menos 2 pontos.")
            _, doc = _get_doc()
            ent = doc.ModelSpace.Add3DPoly(_pts3d_flat(points))
            ent.Closed = bool(closed)
            _apply_layer(ent, doc, layer)
            if color is not None:
                ent.Color = int(color)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_draw_3dpolyline", {"points_count": len(points), "closed": closed}, _exec)


@mcp.tool()
def zwcad_extrude(
    handles: list[str],
    height: float = 10.0,
    taper_angle_deg: float = 0.0,
    path_handle: str | None = None,
    delete_profile: bool = False,
    layer: str | None = None,
) -> dict[str, Any]:
    """Extrude closed 2D curves/regions into 3D solids (by height+taper or along path_handle)."""

    def _exec():
        res = _bridge_call(
            "/extrude",
            {
                "handles": handles,
                "height": height,
                "taper_angle_deg": taper_angle_deg,
                "path_handle": path_handle,
                "delete_profile": delete_profile,
                "layer": layer,
            },
            timeout=30.0,
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_extrude requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_extrude", {"handles": len(handles), "height": height, "path": bool(path_handle)}, _exec)


@mcp.tool()
def zwcad_create_3d_solid(
    shape: str,
    center: list[float] | None = None,
    width: float | None = None,
    length: float | None = None,
    height: float | None = None,
    radius: float | None = None,
    top_radius: float | None = None,
    tube_radius: float | None = None,
    layer: str | None = None,
) -> dict[str, Any]:
    """Create a 3D solid primitive ('box', 'cylinder', 'sphere', 'cone', 'wedge', 'torus')."""

    def _exec():
        res = _bridge_call(
            "/create_3d_solid",
            {
                "shape": shape,
                "center": center,
                "width": width,
                "length": length,
                "height": height,
                "radius": radius,
                "top_radius": top_radius,
                "tube_radius": tube_radius,
                "layer": layer,
            },
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            c = center or [0.0, 0.0, 0.0]
            s = shape.lower().strip()
            ms = doc.ModelSpace
            if s == "box":
                ent = ms.AddBox(_pt3d(c), float(length or 10.0), float(width or 10.0), float(height or 10.0))
            elif s == "cylinder":
                ent = ms.AddCylinder(_pt3d(c), float(radius or 5.0), float(height or 10.0))
            elif s == "sphere":
                ent = ms.AddSphere(_pt3d(c), float(radius or 5.0))
            elif s == "cone":
                ent = ms.AddCone(_pt3d(c), float(radius or 5.0), float(height or 10.0))
            elif s == "wedge":
                ent = ms.AddWedge(_pt3d(c), float(length or 10.0), float(width or 10.0), float(height or 10.0))
            elif s == "torus":
                ent = ms.AddTorus(_pt3d(c), float(radius or 10.0), float(tube_radius or 2.0))
            else:
                raise ValueError(f"Forma 3D desconhecida: {shape}")
            _apply_layer(ent, doc, layer)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_create_3d_solid", {"shape": shape}, _exec)


@mcp.tool()
def zwcad_boolean_3d(
    operation: str,
    target_handle: str,
    tool_handles: list[str],
) -> dict[str, Any]:
    """Perform a 3D solid boolean operation ('union', 'subtract', 'intersect')."""

    def _exec():
        res = _bridge_call(
            "/boolean_3d",
            {"operation": operation, "target_handle": target_handle, "tool_handles": tool_handles},
            timeout=30.0,
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            op = operation.lower().strip()
            op_map = {"union": 0, "intersect": 1, "subtract": 2}
            if op not in op_map:
                raise ValueError(f"Operacao booleana desconhecida: {operation}")
            target = doc.HandleToObject(target_handle)
            for h in tool_handles:
                tool_ent = doc.HandleToObject(h)
                target.Boolean(op_map[op], tool_ent)
            target.Update()
            return _entity_summary(target)

        return _run_com(_impl, timeout=30.0)

    return _run_tool("zwcad_boolean_3d", {"operation": operation, "tools": len(tool_handles)}, _exec)


@mcp.tool()
def zwcad_manage_ucs(
    action: str,
    name: str | None = None,
    origin: list[float] | None = None,
    x_axis: list[float] | None = None,
    y_axis: list[float] | None = None,
) -> dict[str, Any]:
    """Manage User Coordinate System ('get', 'set', 'save', 'list', 'world')."""

    def _exec():
        res = _bridge_call(
            "/manage_ucs",
            {"action": action, "name": name, "origin": origin, "x_axis": x_axis, "y_axis": y_axis},
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_manage_ucs requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_manage_ucs", {"action": action, "name": name}, _exec)


@mcp.tool()
def zwcad_manage_views(
    action: str,
    name: str | None = None,
    preset: str | None = None,
    direction: list[float] | None = None,
    visual_style: str | None = None,
) -> dict[str, Any]:
    """Manage named views, 3D presets ('top','bottom','front','back','left','right','sw_iso','se_iso','ne_iso','nw_iso'), or visual style."""

    def _exec():
        res = _bridge_call(
            "/manage_views",
            {
                "action": action,
                "name": name,
                "preset": preset,
                "direction": direction,
                "visual_style": visual_style,
            },
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_manage_views requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_manage_views", {"action": action, "preset": preset, "name": name}, _exec)


@mcp.tool()
def zwcad_manage_viewports(
    action: str,
    layout: str | None = None,
    center: list[float] | None = None,
    width: float | None = None,
    height: float | None = None,
    handle: str | None = None,
    custom_scale: float | None = None,
    standard_scale: str | None = None,
    locked: bool | None = None,
    on: bool | None = None,
    view_direction: list[float] | None = None,
    view_center: list[float] | None = None,
) -> dict[str, Any]:
    """List, create, or configure PaperSpace/ModelSpace viewports ('list', 'create', 'configure')."""

    def _exec():
        res = _bridge_call(
            "/manage_viewports",
            {
                "action": action,
                "layout": layout,
                "center": center,
                "width": width,
                "height": height,
                "handle": handle,
                "custom_scale": custom_scale,
                "standard_scale": standard_scale,
                "locked": locked,
                "on": on,
                "view_direction": view_direction,
                "view_center": view_center,
            },
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_manage_viewports requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_manage_viewports", {"action": action, "layout": layout}, _exec)


@mcp.tool()
def zwcad_manage_scales(
    action: str,
    name: str | None = None,
    paper_units: float | None = None,
    drawing_units: float | None = None,
) -> dict[str, Any]:
    """List, set current, or add annotation scales ('list', 'set_current', 'add')."""

    def _exec():
        res = _bridge_call(
            "/manage_scales",
            {"action": action, "name": name, "paper_units": paper_units, "drawing_units": drawing_units},
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_manage_scales requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_manage_scales", {"action": action, "name": name}, _exec)


@mcp.tool()
def zwcad_draw_rectangle(
    p1: list[float] | None = None,
    p2: list[float] | None = None,
    center: list[float] | None = None,
    width: float | None = None,
    height: float | None = None,
    rotation_deg: float = 0.0,
    fillet_radius: float = 0.0,
    layer: str | None = None,
    color: int | None = None,
) -> dict[str, Any]:
    """Draw a closed 2D rectangle (by opposite corners p1/p2 or center+width+height, optional rotation and fillet)."""

    def _exec():
        res = _bridge_call(
            "/draw_rectangle",
            {
                "p1": p1,
                "p2": p2,
                "center": center,
                "width": width,
                "height": height,
                "rotation_deg": rotation_deg,
                "fillet_radius": fillet_radius,
                "layer": layer,
                "color": color,
            },
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            if p1 is not None and p2 is not None:
                cx = (float(p1[0]) + float(p2[0])) / 2.0
                cy = (float(p1[1]) + float(p2[1])) / 2.0
                w = abs(float(p2[0]) - float(p1[0]))
                h = abs(float(p2[1]) - float(p1[1]))
            elif center is not None and width is not None and height is not None:
                cx, cy = float(center[0]), float(center[1])
                w, h = float(width), float(height)
            else:
                raise ValueError("Informe p1+p2 ou center+width+height.")
            hw, hh = w / 2.0, h / 2.0
            rad = math.radians(float(rotation_deg))
            cos_a, sin_a = math.cos(rad), math.sin(rad)
            corners = [(-hw, -hh), (hw, -hh), (hw, hh), (-hw, hh)]
            pts = [[cx + x * cos_a - y * sin_a, cy + x * sin_a + y * cos_a] for x, y in corners]
            ent = doc.ModelSpace.AddLightWeightPolyline(_pts2d_flat(pts))
            ent.Closed = True
            _apply_layer(ent, doc, layer)
            if color is not None:
                ent.Color = int(color)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_draw_rectangle", {"layer": layer}, _exec)


@mcp.tool()
def zwcad_draw_polygon(
    center: list[float],
    sides: int = 6,
    radius: float = 5.0,
    inscribed: bool = True,
    rotation_deg: float = 0.0,
    layer: str | None = None,
    color: int | None = None,
) -> dict[str, Any]:
    """Draw a regular polygon (inscribed or circumscribed) as a closed polyline."""

    def _exec():
        res = _bridge_call(
            "/draw_polygon",
            {
                "center": center,
                "sides": sides,
                "radius": radius,
                "inscribed": inscribed,
                "rotation_deg": rotation_deg,
                "layer": layer,
                "color": color,
            },
        )
        if res is not None:
            return res

        def _impl():
            if sides < 3:
                raise ValueError("Poligono precisa de pelo menos 3 lados.")
            _, doc = _get_doc()
            r = float(radius) if inscribed else float(radius) / math.cos(math.pi / sides)
            rot = math.radians(float(rotation_deg))
            cx, cy = float(center[0]), float(center[1])
            pts = [
                [cx + r * math.cos(rot + 2.0 * math.pi * i / sides), cy + r * math.sin(rot + 2.0 * math.pi * i / sides)]
                for i in range(sides)
            ]
            ent = doc.ModelSpace.AddLightWeightPolyline(_pts2d_flat(pts))
            ent.Closed = True
            _apply_layer(ent, doc, layer)
            if color is not None:
                ent.Color = int(color)
            ent.Update()
            return _entity_summary(ent)

        return _run_com(_impl)

    return _run_tool("zwcad_draw_polygon", {"sides": sides, "radius": radius}, _exec)


@mcp.tool()
def zwcad_divide_entity(
    handle: str,
    segments: int | None = None,
    spacing: float | None = None,
    block_name: str | None = None,
    create_points: bool = True,
    layer: str | None = None,
) -> dict[str, Any]:
    """Divide a curve entity into equal segments or by fixed spacing, placing points or blocks."""

    def _exec():
        res = _bridge_call(
            "/divide_entity",
            {
                "handle": handle,
                "segments": segments,
                "spacing": spacing,
                "block_name": block_name,
                "create_points": create_points,
                "layer": layer,
            },
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_divide_entity requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_divide_entity", {"handle": handle, "segments": segments, "spacing": spacing}, _exec)


@mcp.tool()
def zwcad_create_block(
    name: str,
    handles: list[str],
    base_point: list[float],
    replace_with_insert: bool = True,
    description: str | None = None,
) -> dict[str, Any]:
    """Create a block definition from existing entity handles and optionally replace them with an insert."""

    def _exec():
        res = _bridge_call(
            "/create_block",
            {
                "name": name,
                "handles": handles,
                "base_point": base_point,
                "replace_with_insert": replace_with_insert,
                "description": description,
            },
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_create_block requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_create_block", {"name": name, "handles": len(handles)}, _exec)


@mcp.tool()
def zwcad_manage_dimstyle(
    action: str,
    name: str | None = None,
    text_height: float | None = None,
    arrow_size: float | None = None,
    dim_scale: float | None = None,
    precision: int | None = None,
    text_color: int | None = None,
    line_color: int | None = None,
    ext_offset: float | None = None,
    ext_extend: float | None = None,
) -> dict[str, Any]:
    """Manage dimension styles ('list', 'get', 'create', 'set_current', 'configure')."""

    def _exec():
        res = _bridge_call(
            "/manage_dimstyle",
            {
                "action": action,
                "name": name,
                "text_height": text_height,
                "arrow_size": arrow_size,
                "dim_scale": dim_scale,
                "precision": precision,
                "text_color": text_color,
                "line_color": line_color,
                "ext_offset": ext_offset,
                "ext_extend": ext_extend,
            },
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_manage_dimstyle requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_manage_dimstyle", {"action": action, "name": name}, _exec)


@mcp.tool()
def zwcad_manage_linetype(
    action: str,
    name: str | None = None,
    file: str | None = None,
    pattern: list[float] | None = None,
    description: str | None = None,
) -> dict[str, Any]:
    """Manage linetypes ('list', 'load', 'create', 'set_current')."""

    def _exec():
        res = _bridge_call(
            "/manage_linetype",
            {
                "action": action,
                "name": name,
                "file": file,
                "pattern": pattern,
                "description": description,
            },
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_manage_linetype requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_manage_linetype", {"action": action, "name": name}, _exec)


@mcp.tool()
def zwcad_array_entities(
    handles: list[str],
    array_type: str,
    rows: int | None = None,
    cols: int | None = None,
    row_spacing: float | None = None,
    col_spacing: float | None = None,
    center: list[float] | None = None,
    count: int | None = None,
    angle_deg: float | None = None,
    rotate_items: bool = True,
) -> dict[str, Any]:
    """Create a rectangular or polar array from entity handles ('rectangular' or 'polar')."""

    def _exec():
        res = _bridge_call(
            "/array_entities",
            {
                "handles": handles,
                "array_type": array_type,
                "rows": rows,
                "cols": cols,
                "row_spacing": row_spacing,
                "col_spacing": col_spacing,
                "center": center,
                "count": count,
                "angle_deg": angle_deg,
                "rotate_items": rotate_items,
            },
            timeout=30.0,
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_array_entities requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_array_entities", {"array_type": array_type, "handles": len(handles)}, _exec)


@mcp.tool()
def zwcad_manage_textstyle(
    action: str,
    name: str | None = None,
    font_file: str | None = None,
    height: float | None = None,
    width_factor: float | None = None,
    oblique_deg: float | None = None,
) -> dict[str, Any]:
    """Manage text styles ('list', 'create', 'set_current')."""

    def _exec():
        res = _bridge_call(
            "/manage_textstyle",
            {
                "action": action,
                "name": name,
                "font_file": font_file,
                "height": height,
                "width_factor": width_factor,
                "oblique_deg": oblique_deg,
            },
        )
        if res is not None:
            return res
        raise RuntimeError("zwcad_manage_textstyle requer o Bridge .NET carregado no ZWCAD (NETLOAD ZwcadMcpBridge.dll).")

    return _run_tool("zwcad_manage_textstyle", {"action": action, "name": name}, _exec)


@mcp.tool()
def zwcad_manage_layouts(
    action: str,
    name: str | None = None,
    new_name: str | None = None,
) -> dict[str, Any]:
    """Manage drawing layouts ('list', 'create', 'switch', 'delete', 'rename')."""

    def _exec():
        res = _bridge_call(
            "/manage_layouts",
            {"action": action, "name": name, "new_name": new_name},
        )
        if res is not None:
            return res

        def _impl():
            _, doc = _get_doc()
            act = action.lower().strip()
            if act == "list":
                active = doc.ActiveLayout.Name
                layouts = [
                    {"name": doc.Layouts.Item(i).Name, "current": doc.Layouts.Item(i).Name == active}
                    for i in range(int(doc.Layouts.Count))
                ]
                return {"layouts": layouts}
            if act == "create" and name:
                lay = doc.Layouts.Add(name)
                return {"created": lay.Name}
            if act == "switch" and name:
                doc.ActiveLayout = doc.Layouts.Item(name)
                return {"active": name}
            if act == "delete" and name:
                doc.Layouts.Item(name).Delete()
                return {"deleted": name}
            if act == "rename" and name and new_name:
                doc.Layouts.Item(name).Name = new_name
                return {"renamed": name, "new_name": new_name}
            raise ValueError(f"Acao ou parametros invalidos para manage_layouts: {action}")

        return _run_com(_impl)

    return _run_tool("zwcad_manage_layouts", {"action": action, "name": name}, _exec)


def _try_get_drawing_info() -> dict[str, Any] | None:
    try:
        res = _bridge_call("/get_drawing_info", timeout=8.0, retries=0)
        if res is not None:
            return res
    except Exception:
        pass
    try:
        def _impl() -> dict[str, Any]:
            _, doc = _get_doc()
            return {
                "name": doc.Name,
                "full_name": doc.FullName,
                "saved": bool(doc.Saved),
                "active_layer": doc.ActiveLayer.Name,
                "modelspace_count": int(doc.ModelSpace.Count),
            }
        return _run_com(_impl, timeout=8.0, retries=0)
    except Exception:
        return None


def _resolve_export_path(
    output_path: str | None,
    default_prefix: str,
    ext: str,
    drawing_info: dict[str, Any] | None = None,
) -> str:
    clean_out = (output_path or "").strip()
    if clean_out:
        resolved = os.path.abspath(os.path.expanduser(clean_out))
        if not resolved.lower().endswith(f".{ext.lower()}"):
            resolved = f"{resolved}.{ext}"
        os.makedirs(os.path.dirname(resolved), exist_ok=True)
        return resolved

    full_name = str((drawing_info or {}).get("full_name") or "").strip()
    doc_name = str((drawing_info or {}).get("name") or "Drawing1").strip()
    stem = os.path.splitext(os.path.basename(full_name or doc_name))[0] or "Drawing1"
    safe_stem = "".join(c if (c.isalnum() or c in "._-") else "_" for c in stem)

    if full_name and os.path.isabs(full_name) and os.path.isdir(os.path.dirname(full_name)):
        base_dir = os.path.dirname(full_name)
    else:
        base_dir = os.path.join(os.path.expanduser("~"), "Documents")
    os.makedirs(base_dir, exist_ok=True)
    return os.path.join(base_dir, f"{default_prefix}_{safe_stem}.{ext}")


def _normalize_sections(sections: list[dict[str, Any]] | list[str] | str) -> list[dict[str, str]]:
    if isinstance(sections, str):
        return [{"heading": "", "body": sections}] if sections.strip() else []
    normalized: list[dict[str, str]] = []
    for item in sections or []:
        if isinstance(item, dict):
            normalized.append(
                {
                    "heading": str(item.get("heading") or item.get("title") or "").strip(),
                    "body": str(item.get("body") or item.get("content") or item.get("text") or "").strip(),
                }
            )
        else:
            txt = str(item).strip()
            if txt:
                normalized.append({"heading": "", "body": txt})
    return normalized


@mcp.tool()
def zwcad_export_quantities_excel(
    output_path: str | None = None,
    layer_filter: str | None = None,
    entity_types: list[str] | None = None,
) -> dict[str, Any]:
    """Export drawing quantities (counts, lengths, areas grouped by type/layer/block) to a formatted .xlsx file."""

    def _exec():
        import openpyxl
        from openpyxl.styles import Alignment, Font, PatternFill
        from openpyxl.utils import get_column_letter

        drawing_info = _try_get_drawing_info() or {}
        out_path = _resolve_export_path(output_path, "quantitativos", "xlsx", drawing_info)

        entities_resp = _bridge_call(
            "/query_entities",
            {"layer": layer_filter, "entity_type": None, "limit": 10000},
            timeout=45.0,
        )
        if entities_resp is None:
            def _impl_q():
                _, doc = _get_doc()
                ms = doc.ModelSpace
                total = int(ms.Count)
                res_list = []
                for i in range(min(total, 10000)):
                    ent = ms.Item(i)
                    if layer_filter and getattr(ent, "Layer", None) != layer_filter:
                        continue
                    res_list.append(_entity_summary(ent))
                return {"total_in_modelspace": total, "returned": len(res_list), "entities": res_list}
            entities_resp = _run_com(_impl_q, timeout=45.0)

        entities = list(entities_resp.get("entities") or [])
        allowed_types = {t.strip() for t in (entity_types or []) if t and t.strip()}
        if allowed_types:
            entities = [e for e in entities if (e.get("type") or "") in allowed_types]

        groups: dict[tuple[str, str, str], dict[str, Any]] = {}
        total_len = 0.0
        total_area = 0.0
        for ent in entities:
            etype = str(ent.get("type") or "Desconhecido")
            layer = str(ent.get("layer") or "0")
            detail = str(ent.get("name") or "") if etype == "AcDbBlockReference" else ""
            length = float(ent.get("length") or 0.0)
            area = float(ent.get("area") or 0.0)
            total_len += length
            total_area += area
            key = (etype, layer, detail)
            grp = groups.setdefault(
                key,
                {"type": etype, "layer": layer, "detail": detail, "count": 0, "length": 0.0, "area": 0.0},
            )
            grp["count"] += 1
            grp["length"] += length
            grp["area"] += area

        wb = openpyxl.Workbook()
        ws = wb.active
        ws.title = "Resumo"

        header_fill = PatternFill(start_color="1F4E78", end_color="1F4E78", fill_type="solid")
        header_font = Font(bold=True, color="FFFFFF", size=11)
        bold_font = Font(bold=True, size=11)

        ws["A1"] = f"Quantitativos ZWCAD - {drawing_info.get('name') or 'Desenho Ativo'}"
        ws["A1"].font = Font(bold=True, size=14)
        ws["A2"] = f"Total de entidades analisadas: {len(entities)}"
        if layer_filter:
            ws["B2"] = f"Filtro de layer: {layer_filter}"

        headers = ["Tipo", "Layer", "Bloco / Detalhe", "Quantidade", "Comprimento Total", "Area Total"]
        row_idx = 4
        for col_idx, h in enumerate(headers, start=1):
            cell = ws.cell(row=row_idx, column=col_idx, value=h)
            cell.fill = header_fill
            cell.font = header_font
            cell.alignment = Alignment(horizontal="center", vertical="center")

        sorted_groups = sorted(groups.values(), key=lambda g: (g["layer"], g["type"], g["detail"]))
        for grp in sorted_groups:
            row_idx += 1
            ws.cell(row=row_idx, column=1, value=grp["type"])
            ws.cell(row=row_idx, column=2, value=grp["layer"])
            ws.cell(row=row_idx, column=3, value=grp["detail"] or "-")
            ws.cell(row=row_idx, column=4, value=grp["count"])
            ws.cell(row=row_idx, column=5, value=round(grp["length"], 4))
            ws.cell(row=row_idx, column=6, value=round(grp["area"], 4))

        total_row = row_idx + 1
        ws.cell(row=total_row, column=1, value="TOTAL").font = bold_font
        ws.cell(row=total_row, column=4, value=len(entities)).font = bold_font
        ws.cell(row=total_row, column=5, value=round(total_len, 4)).font = bold_font
        ws.cell(row=total_row, column=6, value=round(total_area, 4)).font = bold_font

        ws_det = wb.create_sheet("Detalhes")
        det_headers = ["Handle", "Tipo", "Layer", "Comprimento", "Area", "Texto / Bloco"]
        for col_idx, h in enumerate(det_headers, start=1):
            cell = ws_det.cell(row=1, column=col_idx, value=h)
            cell.fill = header_fill
            cell.font = header_font
            cell.alignment = Alignment(horizontal="center", vertical="center")

        for r_i, ent in enumerate(entities, start=2):
            ws_det.cell(row=r_i, column=1, value=str(ent.get("handle") or ""))
            ws_det.cell(row=r_i, column=2, value=str(ent.get("type") or ""))
            ws_det.cell(row=r_i, column=3, value=str(ent.get("layer") or ""))
            ws_det.cell(row=r_i, column=4, value=round(float(ent.get("length") or 0.0), 4))
            ws_det.cell(row=r_i, column=5, value=round(float(ent.get("area") or 0.0), 4))
            ws_det.cell(row=r_i, column=6, value=str(ent.get("text") or ent.get("name") or ""))

        for sheet in (ws, ws_det):
            for col in sheet.columns:
                max_len = max((len(str(c.value or "")) for c in col), default=10)
                col_letter = get_column_letter(col[0].column)
                sheet.column_dimensions[col_letter].width = min(max(max_len + 4, 12), 50)

        wb.save(out_path)
        return {
            "saved": True,
            "path": out_path,
            "total_entities": len(entities),
            "groups_count": len(sorted_groups),
            "total_length": round(total_len, 4),
            "total_area": round(total_area, 4),
        }

    return _run_tool("zwcad_export_quantities_excel", {"output_path": output_path, "layer_filter": layer_filter}, _exec)


@mcp.tool()
def zwcad_generate_report_docx(
    title: str,
    sections: list[dict[str, Any]] | list[str] | str,
    tables: list[dict[str, Any]] | None = None,
    output_path: str | None = None,
    include_drawing_info: bool = True,
) -> dict[str, Any]:
    """Generate a formatted Word (.docx) engineering report with sections, tables, and optional drawing info."""

    def _exec():
        from docx import Document

        drawing_info = _try_get_drawing_info() if include_drawing_info else None
        out_path = _resolve_export_path(output_path, "relatorio", "docx", drawing_info)
        norm_sections = _normalize_sections(sections)

        doc = Document()
        doc.add_heading(title, level=0)

        if include_drawing_info and drawing_info:
            info_parts = [
                f"Arquivo: {drawing_info.get('name') or '-'}",
                f"Caminho: {drawing_info.get('full_name') or '(nao salvo)'}",
                f"Layer ativo: {drawing_info.get('active_layer') or '-'}",
                f"Entidades no ModelSpace: {drawing_info.get('modelspace_count', '-')}",
            ]
            doc.add_paragraph(" | ".join(info_parts))

        for sec in norm_sections:
            if sec["heading"]:
                doc.add_heading(sec["heading"], level=1)
            if sec["body"]:
                for para in sec["body"].splitlines():
                    if para.strip():
                        doc.add_paragraph(para.strip())

        for tbl_spec in tables or []:
            t_title = str(tbl_spec.get("title") or "").strip()
            if t_title:
                doc.add_heading(t_title, level=2)
            headers = [str(h) for h in (tbl_spec.get("headers") or [])]
            rows = list(tbl_spec.get("rows") or [])
            col_count = len(headers) or (len(rows[0]) if rows else 0)
            if col_count == 0:
                continue
            table = doc.add_table(rows=(1 if headers else 0) + len(rows), cols=col_count)
            table.style = "Table Grid"
            row_offset = 0
            if headers:
                hdr_cells = table.rows[0].cells
                for idx, h in enumerate(headers):
                    hdr_cells[idx].text = h
                    for run in hdr_cells[idx].paragraphs[0].runs:
                        run.bold = True
                row_offset = 1
            for r_idx, r_data in enumerate(rows):
                cells = table.rows[r_idx + row_offset].cells
                for c_idx in range(min(len(r_data), col_count)):
                    cells[c_idx].text = str(r_data[c_idx])

        doc.save(out_path)
        return {
            "saved": True,
            "path": out_path,
            "sections": len(norm_sections),
            "tables": len(tables or []),
        }

    return _run_tool("zwcad_generate_report_docx", {"title": title[:60], "output_path": output_path}, _exec)


@mcp.tool()
def zwcad_generate_report_pdf(
    title: str,
    sections: list[dict[str, Any]] | list[str] | str,
    tables: list[dict[str, Any]] | None = None,
    output_path: str | None = None,
    include_drawing_info: bool = True,
) -> dict[str, Any]:
    """Generate a formatted PDF engineering report with automatic wrapping, pagination, and tables."""

    def _exec():
        from xml.sax.saxutils import escape
        from reportlab.lib import colors
        from reportlab.lib.pagesizes import A4
        from reportlab.lib.styles import getSampleStyleSheet
        from reportlab.platypus import Paragraph, SimpleDocTemplate, Spacer, Table, TableStyle

        drawing_info = _try_get_drawing_info() if include_drawing_info else None
        out_path = _resolve_export_path(output_path, "relatorio", "pdf", drawing_info)
        norm_sections = _normalize_sections(sections)

        styles = getSampleStyleSheet()
        story: list[Any] = []
        story.append(Paragraph(escape(title), styles["Title"]))
        story.append(Spacer(1, 10))

        if include_drawing_info and drawing_info:
            info_line = (
                f"<b>Arquivo:</b> {escape(str(drawing_info.get('name') or '-'))} | "
                f"<b>Layer ativo:</b> {escape(str(drawing_info.get('active_layer') or '-'))} | "
                f"<b>Entidades:</b> {escape(str(drawing_info.get('modelspace_count', '-')))}"
            )
            story.append(Paragraph(info_line, styles["Normal"]))
            story.append(Spacer(1, 12))

        for sec in norm_sections:
            if sec["heading"]:
                story.append(Paragraph(escape(sec["heading"]), styles["Heading2"]))
                story.append(Spacer(1, 4))
            if sec["body"]:
                for para in sec["body"].splitlines():
                    if para.strip():
                        story.append(Paragraph(escape(para.strip()), styles["Normal"]))
                        story.append(Spacer(1, 4))
                story.append(Spacer(1, 6))

        for tbl_spec in tables or []:
            t_title = str(tbl_spec.get("title") or "").strip()
            if t_title:
                story.append(Paragraph(escape(t_title), styles["Heading3"]))
                story.append(Spacer(1, 4))
            headers = [str(h) for h in (tbl_spec.get("headers") or [])]
            rows = [[str(c) for c in r] for r in (tbl_spec.get("rows") or [])]
            data: list[list[Any]] = []
            if headers:
                data.append([Paragraph(f"<b>{escape(h)}</b>", styles["Normal"]) for h in headers])
            for r in rows:
                data.append([Paragraph(escape(c), styles["Normal"]) for c in r])
            if not data:
                continue
            tbl = Table(data, repeatRows=1 if headers else 0)
            tbl.setStyle(
                TableStyle(
                    [
                        ("BACKGROUND", (0, 0), (-1, 0), colors.HexColor("#1F4E78")) if headers else ("VALIGN", (0, 0), (-1, -1), "TOP"),
                        ("TEXTCOLOR", (0, 0), (-1, 0), colors.whitesmoke) if headers else ("VALIGN", (0, 0), (-1, -1), "TOP"),
                        ("GRID", (0, 0), (-1, -1), 0.5, colors.grey),
                        ("VALIGN", (0, 0), (-1, -1), "TOP"),
                        ("LEFTPADDING", (0, 0), (-1, -1), 6),
                        ("RIGHTPADDING", (0, 0), (-1, -1), 6),
                        ("TOPPADDING", (0, 0), (-1, -1), 4),
                        ("BOTTOMPADDING", (0, 0), (-1, -1), 4),
                    ]
                )
            )
            story.append(tbl)
            story.append(Spacer(1, 12))

        pdf_doc = SimpleDocTemplate(out_path, pagesize=A4, title=title)
        pdf_doc.build(story)
        return {
            "saved": True,
            "path": out_path,
            "sections": len(norm_sections),
            "tables": len(tables or []),
        }

    return _run_tool("zwcad_generate_report_pdf", {"title": title[:60], "output_path": output_path}, _exec)


if __name__ == "__main__":
    mcp.run(transport="stdio")
