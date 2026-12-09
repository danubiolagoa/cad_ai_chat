using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.Colors;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Geometry;
using ZwSoft.ZwCAD.Runtime;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;

[assembly: ExtensionApplication(typeof(ZwcadMcpBridge.BridgePlugin))]
[assembly: CommandClass(typeof(ZwcadMcpBridge.BridgePlugin))]

namespace ZwcadMcpBridge
{
    public class BridgePlugin : IExtensionApplication
    {
        public const string ListenUrl = "http://127.0.0.1:18432/";

        public static event Action<string> OnBridgeAction;
        public static volatile bool FollowDrawing = true;

        private static HttpListener _listener;
        private static CancellationTokenSource _cts;
        private static Control _uiInvoker;
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        public void Initialize()
        {
            try
            {
                _uiInvoker = new Control();
                _uiInvoker.CreateControl();

                _cts = new CancellationTokenSource();
                _listener = new HttpListener();
                _listener.Prefixes.Add(ListenUrl);
                _listener.Start();

                Task.Run(() => AcceptLoopAsync(_cts.Token));

                var doc = ZwApp.DocumentManager.MdiActiveDocument;
                doc?.Editor?.WriteMessage($"\n[CAD AI Chat for ZWCAD] Ativo em {ListenUrl} (tempo real)\n");
            }
            catch (System.Exception ex)
            {
                var doc = ZwApp.DocumentManager.MdiActiveDocument;
                doc?.Editor?.WriteMessage($"\n[CAD AI Chat for ZWCAD] Erro ao iniciar: {ex.Message}\n");
            }
        }

        public void Terminate()
        {
            try
            {
                _cts?.Cancel();
                _cts?.Dispose();
                _cts = null;
                _listener?.Stop();
                _listener?.Close();
                _listener = null;
                if (_uiInvoker != null && !_uiInvoker.IsDisposed)
                {
                    if (_uiInvoker.InvokeRequired)
                        _uiInvoker.BeginInvoke(new Action(() => _uiInvoker?.Dispose()));
                    else
                        _uiInvoker.Dispose();
                }
                _uiInvoker = null;
            }
            catch { }
        }

        [CommandMethod("MCPSTATUS")]
        public void CmdMcpStatus()
        {
            var doc = ZwApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            var active = _listener != null && _listener.IsListening;
            doc.Editor.WriteMessage($"\n[CAD AI Chat for ZWCAD] Status={(active ? "ATIVO" : "PARADO")} URL={ListenUrl}\n");
        }

        [CommandMethod("MCPCHAT")]
        public void CmdMcpChat()
        {
            ChatPaletteHost.Show();
        }

        private static async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
            {
                try
                {
                    var ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                    _ = Task.Run(() => HandleRequestAsync(ctx), ct);
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch { }
            }
        }

        private static async Task HandleRequestAsync(HttpListenerContext ctx)
        {
            int statusCode = 200;
            object payload;

            try
            {
                string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
                if (string.IsNullOrEmpty(path)) path = "/";

                string bodyStr = "";
                if (ctx.Request.HasEntityBody)
                {
                    using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8);
                    bodyStr = await reader.ReadToEndAsync().ConfigureAwait(false);
                }

                var req = string.IsNullOrWhiteSpace(bodyStr)
                    ? new Dictionary<string, object>()
                    : Json.Deserialize<Dictionary<string, object>>(bodyStr) ?? new Dictionary<string, object>();

                if (path == "/run_lisp")
                {
                    payload = await HandleRunLispAsync(req).ConfigureAwait(false);
                }
                else
                {
                    payload = await RunOnUiThreadAsync(() => DispatchRoute(path, req)).ConfigureAwait(false);
                }
            }
            catch (System.Exception ex)
            {
                statusCode = 500;
                payload = new Dictionary<string, object>
                {
                    ["error"] = ex.Message,
                    ["type"] = ex.GetType().Name
                };
            }

            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(payload));
                ctx.Response.StatusCode = statusCode;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                try { ctx.Response.OutputStream.Close(); } catch { }
                try { ctx.Response.Close(); } catch { }
            }
        }

        private static Task<object> RunOnUiThreadAsync(Func<object> fn)
        {
            var tcs = new TaskCompletionSource<object>();
            if (_uiInvoker == null || !_uiInvoker.IsHandleCreated)
            {
                tcs.SetException(new InvalidOperationException("UI invoker nao inicializado."));
                return tcs.Task;
            }

            _uiInvoker.BeginInvoke(new Action(() =>
            {
                try
                {
                    tcs.SetResult(fn());
                }
                catch (System.Exception ex)
                {
                    tcs.SetException(ex);
                }
            }));
            return tcs.Task;
        }

        private static Document RequireDoc()
        {
            var doc = ZwApp.DocumentManager.MdiActiveDocument;
            if (doc == null) throw new InvalidOperationException("Nenhum documento ativo no ZWCAD.");
            return doc;
        }

        private static object DispatchRoute(string path, Dictionary<string, object> req)
        {
            switch (path)
            {
                case "/health":
                case "/connect":
                    return HandleHealth();
                case "/list_documents":
                    return HandleListDocuments();
                case "/new_document":
                    return HandleNewDocument();
                case "/open_document":
                    return HandleOpenDocument(GetStr(req, "path"));
                case "/save_document":
                    return HandleSaveDocument(GetStr(req, "path", null));
                case "/list_layers":
                    return HandleListLayers();
                case "/set_layer":
                    return HandleSetLayer(
                        GetStr(req, "name"),
                        GetIntNullable(req, "color"),
                        GetBool(req, "create_if_missing", true));
                case "/query_entities":
                    return HandleQueryEntities(
                        GetStr(req, "layer", null),
                        GetStr(req, "entity_type", null),
                        GetInt(req, "limit", 100));
                case "/draw_line":
                    return HandleDrawLine(
                        GetPoint3d(req, "start"),
                        GetPoint3d(req, "end"),
                        GetStr(req, "layer", null));
                case "/draw_polyline":
                    return HandleDrawPolyline(
                        GetPoints2d(req, "points"),
                        GetBool(req, "closed", false),
                        GetStr(req, "layer", null));
                case "/draw_circle":
                    return HandleDrawCircle(
                        GetPoint3d(req, "center"),
                        GetDouble(req, "radius"),
                        GetStr(req, "layer", null));
                case "/draw_text":
                    return HandleDrawText(
                        GetStr(req, "text"),
                        GetPoint3d(req, "position"),
                        GetDouble(req, "height", 0.25),
                        GetDouble(req, "rotation_deg", 0.0),
                        GetStr(req, "layer", null));
                case "/draw_arc":
                    return HandleDrawArc(
                        GetPoint3d(req, "center"),
                        GetDouble(req, "radius"),
                        GetDouble(req, "start_angle_deg", 0.0),
                        GetDouble(req, "end_angle_deg", 180.0),
                        GetStr(req, "layer", null));
                case "/draw_ellipse":
                    return HandleDrawEllipse(
                        GetPoint3d(req, "center"),
                        GetVector3d(req, "major_axis"),
                        GetDouble(req, "radius_ratio", 0.5),
                        GetStr(req, "layer", null));
                case "/draw_spline":
                    return HandleDrawSpline(
                        GetPoint3dList(req, "points"),
                        GetBool(req, "closed", false),
                        GetStr(req, "layer", null));
                case "/draw_mtext":
                    return HandleDrawMText(
                        GetStr(req, "text"),
                        GetPoint3d(req, "position"),
                        GetDouble(req, "width", 10.0),
                        GetDouble(req, "height", 0.25),
                        GetDouble(req, "rotation_deg", 0.0),
                        GetStr(req, "layer", null));
                case "/draw_hatch":
                    return HandleDrawHatch(
                        GetStringList(req, "boundary_handles"),
                        GetStr(req, "pattern", "SOLID"),
                        GetDouble(req, "scale", 1.0),
                        GetDouble(req, "angle_deg", 0.0),
                        GetStr(req, "layer", null));
                case "/draw_dimension":
                    return HandleDrawDimension(
                        GetStr(req, "dim_type", "aligned"),
                        GetPoint3dNullable(req, "p1"),
                        GetPoint3dNullable(req, "p2"),
                        GetPoint3dNullable(req, "text_position"),
                        GetPoint3dNullable(req, "center"),
                        GetStr(req, "layer", null));
                case "/insert_block":
                    return HandleInsertBlock(
                        GetStr(req, "block_name_or_path"),
                        GetPoint3d(req, "position"),
                        GetDoubleList(req, "scale"),
                        GetDouble(req, "rotation_deg", 0.0),
                        GetStr(req, "layer", null));
                case "/modify_entity":
                    return HandleModifyEntity(
                        GetStr(req, "handle"),
                        GetStr(req, "layer", null),
                        GetIntNullable(req, "color"),
                        GetStr(req, "linetype", null),
                        GetStr(req, "text", null),
                        GetDoubleNullable(req, "radius"),
                        req.TryGetValue("lineweight", out var mlw) ? mlw : null,
                        GetDoubleNullable(req, "linetype_scale"));
                case "/transform_entities":
                    return HandleTransformEntities(
                        GetStringList(req, "handles"),
                        GetStr(req, "operation", "move"),
                        GetPoint3dNullable(req, "base_point"),
                        GetPoint3dNullable(req, "to_point"),
                        GetDouble(req, "angle_deg", 0.0),
                        GetDouble(req, "scale_factor", 1.0),
                        GetPoint3dNullable(req, "mirror_end"),
                        GetBool(req, "copy", false));
                case "/copy_entities":
                    return HandleCopyEntities(
                        GetStringList(req, "handles"),
                        GetPoint3d(req, "from_point"),
                        GetPoint3d(req, "to_point"));
                case "/offset_entity":
                    return HandleOffsetEntity(
                        GetStr(req, "handle"),
                        GetDouble(req, "distance"));
                case "/explode_entity":
                    return HandleExplodeEntity(GetStr(req, "handle"));
                case "/delete_entities":
                    return HandleDeleteEntities(GetStringList(req, "handles"));
                case "/get_selection":
                    return HandleGetSelection();
                case "/set_selection":
                    return HandleSetSelection(GetStringList(req, "handles"));
                case "/get_entity_properties":
                    return HandleGetEntityProperties(GetStr(req, "handle"));
                case "/measure_entities":
                    return HandleMeasureEntities(
                        GetStringList(req, "handles"),
                        GetPoint3dNullable(req, "p1"),
                        GetPoint3dNullable(req, "p2"));
                case "/list_blocks":
                    return HandleListBlocks();
                case "/manage_layer":
                    return HandleManageLayer(
                        GetStr(req, "name"),
                        GetBoolNullable(req, "on"),
                        GetBoolNullable(req, "freeze"),
                        GetBoolNullable(req, "lock"),
                        GetIntNullable(req, "color"),
                        GetStr(req, "linetype", null),
                        GetBool(req, "delete", false),
                        req.TryGetValue("lineweight", out var llw) ? llw : null,
                        GetBoolNullable(req, "plot"),
                        GetStr(req, "description", null));
                case "/zoom_entities":
                    return HandleZoomEntities(
                        GetStringList(req, "handles"),
                        GetPoint3dNullable(req, "min_point"),
                        GetPoint3dNullable(req, "max_point"));
                case "/get_drawing_info":
                    return HandleGetDrawingInfo();
                case "/undo":
                    return HandleUndo(GetInt(req, "steps", 1));
                case "/redo":
                    return HandleRedo(GetInt(req, "steps", 1));
                case "/purge":
                    return HandlePurge();
                case "/draw_3dpolyline":
                    return HandleDraw3dPolyline(
                        GetPoint3dList(req, "points"),
                        GetBool(req, "closed", false),
                        GetStr(req, "layer", null),
                        GetIntNullable(req, "color"));
                case "/extrude":
                    return HandleExtrude(
                        GetStringList(req, "handles"),
                        GetDouble(req, "height", 10.0),
                        GetDouble(req, "taper_angle_deg", 0.0),
                        GetStr(req, "path_handle", null),
                        GetBool(req, "delete_profile", false),
                        GetStr(req, "layer", null));
                case "/create_3d_solid":
                    return HandleCreate3dSolid(
                        GetStr(req, "shape", "box"),
                        GetPoint3dNullable(req, "center") ?? Point3d.Origin,
                        GetDouble(req, "width", 10.0),
                        GetDouble(req, "length", 10.0),
                        GetDouble(req, "height", 10.0),
                        GetDouble(req, "radius", 5.0),
                        GetDouble(req, "top_radius", 0.0),
                        GetDouble(req, "tube_radius", 1.0),
                        GetStr(req, "layer", null));
                case "/boolean_3d":
                    return HandleBoolean3d(
                        GetStr(req, "operation", "union"),
                        GetStr(req, "target_handle"),
                        GetStringList(req, "tool_handles"));
                case "/manage_ucs":
                    return HandleManageUcs(
                        GetStr(req, "action", "get"),
                        GetStr(req, "name", null),
                        GetPoint3dNullable(req, "origin"),
                        GetPoint3dNullable(req, "x_axis"),
                        GetPoint3dNullable(req, "y_axis"));
                case "/manage_views":
                    return HandleManageViews(
                        GetStr(req, "action", "list"),
                        GetStr(req, "name", null),
                        GetStr(req, "preset", null),
                        GetPoint3dNullable(req, "direction"),
                        GetStr(req, "visual_style", null));
                case "/manage_viewports":
                    return HandleManageViewports(
                        GetStr(req, "action", "list"),
                        GetStr(req, "layout", null),
                        GetPoint3dNullable(req, "center"),
                        GetDoubleNullable(req, "width"),
                        GetDoubleNullable(req, "height"),
                        GetStr(req, "handle", null),
                        GetDoubleNullable(req, "custom_scale"),
                        GetStr(req, "standard_scale", null),
                        GetBoolNullable(req, "locked"),
                        GetBoolNullable(req, "on"),
                        GetPoint3dNullable(req, "view_direction"),
                        GetPoint3dNullable(req, "view_center"));
                case "/manage_scales":
                    return HandleManageScales(
                        GetStr(req, "action", "list"),
                        GetStr(req, "name", null),
                        GetDouble(req, "paper_units", 1.0),
                        GetDouble(req, "drawing_units", 1.0));
                case "/draw_rectangle":
                    return HandleDrawRectangle(
                        GetPoint3dNullable(req, "p1"),
                        GetPoint3dNullable(req, "p2"),
                        GetPoint3dNullable(req, "center"),
                        GetDoubleNullable(req, "width"),
                        GetDoubleNullable(req, "height"),
                        GetDouble(req, "rotation_deg", 0.0),
                        GetDouble(req, "fillet_radius", 0.0),
                        GetStr(req, "layer", null),
                        GetIntNullable(req, "color"));
                case "/draw_polygon":
                    return HandleDrawPolygon(
                        GetPoint3dNullable(req, "center") ?? Point3d.Origin,
                        GetInt(req, "sides", 6),
                        GetDouble(req, "radius", 5.0),
                        GetBool(req, "inscribed", true),
                        GetDouble(req, "rotation_deg", 0.0),
                        GetStr(req, "layer", null),
                        GetIntNullable(req, "color"));
                case "/divide_entity":
                    return HandleDivideEntity(
                        GetStr(req, "handle"),
                        GetIntNullable(req, "segments"),
                        GetDoubleNullable(req, "spacing"),
                        GetStr(req, "block_name", null),
                        GetBool(req, "create_points", true),
                        GetStr(req, "layer", null));
                case "/create_block":
                    return HandleCreateBlock(
                        GetStr(req, "name"),
                        GetStringList(req, "handles"),
                        GetPoint3dNullable(req, "base_point") ?? Point3d.Origin,
                        GetBool(req, "replace_with_insert", true),
                        GetStr(req, "description", null));
                case "/manage_dimstyle":
                    return HandleManageDimStyle(
                        GetStr(req, "action", "list"),
                        GetStr(req, "name", null),
                        GetDoubleNullable(req, "text_height"),
                        GetDoubleNullable(req, "arrow_size"),
                        GetDoubleNullable(req, "dim_scale"),
                        GetIntNullable(req, "precision"),
                        GetIntNullable(req, "text_color"),
                        GetIntNullable(req, "line_color"),
                        GetDoubleNullable(req, "ext_offset"),
                        GetDoubleNullable(req, "ext_extend"));
                case "/manage_linetype":
                    return HandleManageLinetype(
                        GetStr(req, "action", "list"),
                        GetStr(req, "name", null),
                        GetStr(req, "file", null),
                        GetDoubleList(req, "pattern"),
                        GetStr(req, "description", null));
                case "/array_entities":
                    return HandleArrayEntities(
                        GetStringList(req, "handles"),
                        GetStr(req, "array_type", "rectangular"),
                        GetInt(req, "rows", 2),
                        GetInt(req, "cols", 2),
                        GetDouble(req, "row_spacing", 10.0),
                        GetDouble(req, "col_spacing", 10.0),
                        GetPoint3dNullable(req, "center") ?? Point3d.Origin,
                        GetInt(req, "count", 6),
                        GetDouble(req, "angle_deg", 360.0),
                        GetBool(req, "rotate_items", true));
                case "/manage_textstyle":
                    return HandleManageTextStyle(
                        GetStr(req, "action", "list"),
                        GetStr(req, "name", null),
                        GetStr(req, "font_file", null),
                        GetDoubleNullable(req, "height"),
                        GetDoubleNullable(req, "width_factor"),
                        GetDoubleNullable(req, "oblique_deg"));
                case "/manage_layouts":
                    return HandleManageLayouts(
                        GetStr(req, "action", "list"),
                        GetStr(req, "name", null),
                        GetStr(req, "new_name", null));
                case "/send_command":
                    return HandleSendCommand(GetStr(req, "command"));
                case "/zoom_extents":
                    return HandleZoomExtents();
                case "/list_lisps":
                    return HandleListLisps(GetBool(req, "include_support_paths", true));
                case "/load_lisp":
                    return HandleLoadLisp(GetStr(req, "path"));
                default:
                    throw new InvalidOperationException($"Rota desconhecida: {path}");
            }
        }

        private static object HandleHealth()
        {
            var doc = ZwApp.DocumentManager.MdiActiveDocument;
            int count = 0;
            string activeLayer = null;
            if (doc != null)
            {
                using (doc.LockDocument())
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                    foreach (ObjectId _ in ms) count++;
                    var lyr = (LayerTableRecord)tr.GetObject(doc.Database.Clayer, OpenMode.ForRead);
                    activeLayer = lyr.Name;
                    tr.Commit();
                }
            }
            return new Dictionary<string, object>
            {
                ["connected"] = true,
                ["mode"] = "zwcad-dotnet-bridge",
                ["name"] = "ZWCAD",
                ["version"] = ZwApp.Version?.ToString() ?? "2025",
                ["visible"] = true,
                ["documents_count"] = ZwApp.DocumentManager.Count,
                ["active_document"] = doc != null ? Path.GetFileName(doc.Name) : null,
                ["active_document_path"] = doc?.Name,
                ["modelspace_count"] = count,
                ["active_layer"] = activeLayer,
            };
        }

        private static object HandleListDocuments()
        {
            var active = ZwApp.DocumentManager.MdiActiveDocument;
            var list = new List<object>();
            foreach (Document d in ZwApp.DocumentManager)
            {
                list.Add(new Dictionary<string, object>
                {
                    ["name"] = Path.GetFileName(d.Name),
                    ["full_name"] = d.Name,
                    ["active"] = active != null && d == active,
                });
            }
            return list;
        }

        private static object HandleNewDocument()
        {
            var doc = ZwApp.DocumentManager.Add("acad.dwt");
            ZwApp.DocumentManager.MdiActiveDocument = doc;
            return new Dictionary<string, object>
            {
                ["name"] = Path.GetFileName(doc.Name),
                ["full_name"] = doc.Name,
            };
        }

        private static object HandleOpenDocument(string path)
        {
            var doc = ZwApp.DocumentManager.Open(path, false);
            ZwApp.DocumentManager.MdiActiveDocument = doc;
            return new Dictionary<string, object>
            {
                ["name"] = Path.GetFileName(doc.Name),
                ["full_name"] = doc.Name,
            };
        }

        private static object HandleSaveDocument(string path)
        {
            var doc = RequireDoc();
            string targetPath = !string.IsNullOrWhiteSpace(path) ? path : doc.Name;
            if (!Path.IsPathRooted(targetPath) || !Directory.Exists(Path.GetDirectoryName(targetPath)))
                throw new InvalidOperationException("Desenho ainda nao possui caminho salvo. Informe 'path' completo para salvar.");
            doc.Database.SaveAs(targetPath, DwgVersion.Current);
            NotifyAction(doc, $"Desenho salvo em {Path.GetFileName(targetPath)}");
            return new Dictionary<string, object>
            {
                ["saved"] = true,
                ["name"] = Path.GetFileName(doc.Name),
                ["full_name"] = targetPath,
            };
        }

        private static object HandleListLayers()
        {
            var doc = RequireDoc();
            var list = new List<object>();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var lt = (LayerTable)tr.GetObject(doc.Database.LayerTableId, OpenMode.ForRead);
                var clayer = doc.Database.Clayer;
                foreach (ObjectId id in lt)
                {
                    var lyr = (LayerTableRecord)tr.GetObject(id, OpenMode.ForRead);
                    list.Add(new Dictionary<string, object>
                    {
                        ["name"] = lyr.Name,
                        ["color"] = lyr.Color.ColorIndex,
                        ["layer_on"] = !lyr.IsOff,
                        ["freeze"] = lyr.IsFrozen,
                        ["lock"] = lyr.IsLocked,
                        ["current"] = id == clayer,
                    });
                }
                tr.Commit();
            }
            return list;
        }

        private static object HandleSetLayer(string name, int? color, bool createIfMissing)
        {
            var doc = RequireDoc();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var lt = (LayerTable)tr.GetObject(doc.Database.LayerTableId, OpenMode.ForRead);
                ObjectId layerId;
                if (lt.Has(name))
                {
                    layerId = lt[name];
                }
                else
                {
                    if (!createIfMissing) throw new InvalidOperationException($"Layer '{name}' nao encontrado.");
                    lt.UpgradeOpen();
                    var newLyr = new LayerTableRecord { Name = name };
                    if (color.HasValue)
                        newLyr.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)color.Value);
                    layerId = lt.Add(newLyr);
                    tr.AddNewlyCreatedDBObject(newLyr, true);
                }

                var lyr = (LayerTableRecord)tr.GetObject(layerId, OpenMode.ForWrite);
                if (color.HasValue)
                    lyr.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)color.Value);

                doc.Database.Clayer = layerId;
                tr.Commit();

                NotifyAction(doc, $"Layer ativa: {lyr.Name}");
                return new Dictionary<string, object>
                {
                    ["name"] = lyr.Name,
                    ["color"] = lyr.Color.ColorIndex,
                    ["current"] = true,
                };
            }
        }

        private static void EnsureLayerAndApply(Transaction tr, Database db, Entity ent, string layer)
        {
            if (string.IsNullOrWhiteSpace(layer)) return;
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (!lt.Has(layer))
            {
                lt.UpgradeOpen();
                var lyr = new LayerTableRecord { Name = layer };
                lt.Add(lyr);
                tr.AddNewlyCreatedDBObject(lyr, true);
            }
            ent.Layer = layer;
        }

        private static Dictionary<string, object> SummarizeEntity(Entity ent)
        {
            var d = new Dictionary<string, object>
            {
                ["handle"] = ent.Handle.ToString(),
                ["type"] = ent.GetType().Name,
                ["layer"] = ent.Layer,
            };
            if (ent is Line ln)
            {
                d["start"] = new[] { ln.StartPoint.X, ln.StartPoint.Y, ln.StartPoint.Z };
                d["end"] = new[] { ln.EndPoint.X, ln.EndPoint.Y, ln.EndPoint.Z };
                d["length"] = Math.Round(ln.Length, 6);
            }
            else if (ent is Circle c)
            {
                d["center"] = new[] { c.Center.X, c.Center.Y, c.Center.Z };
                d["radius"] = Math.Round(c.Radius, 6);
            }
            else if (ent is Polyline pl)
            {
                var pts = new List<double[]>();
                for (int i = 0; i < pl.NumberOfVertices; i++)
                {
                    var p = pl.GetPoint2dAt(i);
                    pts.Add(new[] { p.X, p.Y });
                }
                d["vertices"] = pts;
                d["closed"] = pl.Closed;
                d["length"] = Math.Round(pl.Length, 6);
            }
            else if (ent is DBText txt)
            {
                d["text"] = txt.TextString;
                d["position"] = new[] { txt.Position.X, txt.Position.Y, txt.Position.Z };
                d["height"] = Math.Round(txt.Height, 6);
            }
            else if (ent is MText mtxt)
            {
                d["text"] = mtxt.Contents;
                d["position"] = new[] { mtxt.Location.X, mtxt.Location.Y, mtxt.Location.Z };
                d["height"] = Math.Round(mtxt.TextHeight, 6);
            }
            else if (ent is BlockReference br)
            {
                d["name"] = br.Name;
                d["position"] = new[] { br.Position.X, br.Position.Y, br.Position.Z };
                d["rotation_deg"] = Math.Round(br.Rotation * 180.0 / Math.PI, 4);
            }
            else if (ent is Arc arc)
            {
                d["center"] = new[] { arc.Center.X, arc.Center.Y, arc.Center.Z };
                d["radius"] = Math.Round(arc.Radius, 6);
                d["start_angle_deg"] = Math.Round(arc.StartAngle * 180.0 / Math.PI, 4);
                d["end_angle_deg"] = Math.Round(arc.EndAngle * 180.0 / Math.PI, 4);
                d["length"] = Math.Round(arc.Length, 6);
            }
            else if (ent is Ellipse el)
            {
                d["center"] = new[] { el.Center.X, el.Center.Y, el.Center.Z };
                d["major_axis"] = new[] { el.MajorAxis.X, el.MajorAxis.Y, el.MajorAxis.Z };
                d["radius_ratio"] = Math.Round(el.RadiusRatio, 6);
            }
            else if (ent is Spline sp)
            {
                d["degree"] = sp.Degree;
                d["closed"] = sp.Closed;
                d["num_fit_points"] = sp.NumFitPoints;
            }
            else if (ent is Hatch h)
            {
                d["pattern"] = h.PatternName;
                d["scale"] = Math.Round(h.PatternScale, 6);
                try { d["area"] = Math.Round(h.Area, 6); } catch { }
            }
            else if (ent is Dimension dim)
            {
                d["dimension_text"] = dim.DimensionText;
                d["measurement"] = Math.Round(dim.Measurement, 6);
            }
            else if (ent is Polyline3d pl3d)
            {
                d["closed"] = pl3d.Closed;
                try { d["length"] = Math.Round(pl3d.Length, 6); } catch { }
            }
            else if (ent is Solid3d s3d)
            {
                try
                {
                    var mp = s3d.MassProperties;
                    d["volume"] = Math.Round(mp.Volume, 6);
                    d["centroid"] = new[] { mp.Centroid.X, mp.Centroid.Y, mp.Centroid.Z };
                }
                catch { }
            }
            else if (ent is Viewport vp)
            {
                d["number"] = vp.Number;
                d["center"] = new[] { vp.CenterPoint.X, vp.CenterPoint.Y, vp.CenterPoint.Z };
                d["width"] = Math.Round(vp.Width, 4);
                d["height"] = Math.Round(vp.Height, 4);
                d["custom_scale"] = Math.Round(vp.CustomScale, 6);
                d["locked"] = vp.Locked;
                d["on"] = vp.On;
            }
            return d;
        }

        private static void NotifyAction(Document doc, string message)
        {
            try
            {
                doc?.Editor?.WriteMessage($"\n[AI] {message}\n");
            }
            catch { }
            try
            {
                OnBridgeAction?.Invoke(message);
            }
            catch { }
        }

        private static void FocusOnExtents(Document doc, Extents3d? ext)
        {
            doc.Editor.UpdateScreen();
            if (!FollowDrawing || !ext.HasValue) return;
            try
            {
                var min = ext.Value.MinPoint;
                var max = ext.Value.MaxPoint;
                double w = Math.Max(max.X - min.X, 4.0);
                double h = Math.Max(max.Y - min.Y, 4.0);
                double pad = Math.Max(w, h) * 0.6;
                var view = doc.Editor.GetCurrentView();
                double curW = view.Width;
                double curH = view.Height;
                double cx = (min.X + max.X) * 0.5;
                double cy = (min.Y + max.Y) * 0.5;
                bool inside =
                    min.X >= view.CenterPoint.X - curW * 0.45 &&
                    max.X <= view.CenterPoint.X + curW * 0.45 &&
                    min.Y >= view.CenterPoint.Y - curH * 0.45 &&
                    max.Y <= view.CenterPoint.Y + curH * 0.45;
                if (!inside)
                {
                    view.CenterPoint = new Point2d(cx, cy);
                    view.Width = Math.Max(curW, w + pad * 2);
                    view.Height = Math.Max(curH, h + pad * 2);
                    doc.Editor.SetCurrentView(view);
                    doc.Editor.UpdateScreen();
                }
            }
            catch { }
        }

        private static object HandleQueryEntities(string layer, string entityType, int limit)
        {
            var doc = RequireDoc();
            var results = new List<object>();
            int total = 0;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                foreach (ObjectId id in ms)
                {
                    total++;
                    if (results.Count >= limit) continue;
                    if (tr.GetObject(id, OpenMode.ForRead) is Entity ent)
                    {
                        if (!string.IsNullOrEmpty(layer) && ent.Layer != layer) continue;
                        if (!string.IsNullOrEmpty(entityType) && ent.GetType().Name != entityType) continue;
                        results.Add(SummarizeEntity(ent));
                    }
                }
                tr.Commit();
            }
            return new Dictionary<string, object>
            {
                ["total_in_modelspace"] = total,
                ["returned"] = results.Count,
                ["entities"] = results,
            };
        }

        private static object HandleDrawLine(Point3d start, Point3d end, string layer)
        {
            var doc = RequireDoc();
            Dictionary<string, object> res;
            Extents3d? ext = null;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var line = new Line(start, end);
                EnsureLayerAndApply(tr, doc.Database, line, layer);
                ms.AppendEntity(line);
                tr.AddNewlyCreatedDBObject(line, true);
                res = SummarizeEntity(line);
                try { ext = line.GeometricExtents; } catch { }
                tr.Commit();
            }
            FocusOnExtents(doc, ext);
            NotifyAction(doc, $"+Linha ({start.X:0.##},{start.Y:0.##}) -> ({end.X:0.##},{end.Y:0.##})");
            return res;
        }

        private static object HandleDrawPolyline(List<Point2d> pts, bool closed, string layer)
        {
            if (pts.Count < 2) throw new ArgumentException("Polilinha precisa de pelo menos 2 pontos.");
            var doc = RequireDoc();
            Dictionary<string, object> res;
            Extents3d? ext = null;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var pl = new Polyline();
                for (int i = 0; i < pts.Count; i++)
                    pl.AddVertexAt(i, pts[i], 0, 0, 0);
                pl.Closed = closed;
                EnsureLayerAndApply(tr, doc.Database, pl, layer);
                ms.AppendEntity(pl);
                tr.AddNewlyCreatedDBObject(pl, true);
                res = SummarizeEntity(pl);
                try { ext = pl.GeometricExtents; } catch { }
                tr.Commit();
            }
            FocusOnExtents(doc, ext);
            NotifyAction(doc, $"+Polilinha ({pts.Count} vertices{(closed ? ", fechada" : "")})");
            return res;
        }

        private static object HandleDrawCircle(Point3d center, double radius, string layer)
        {
            var doc = RequireDoc();
            Dictionary<string, object> res;
            Extents3d? ext = null;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var circle = new Circle(center, Vector3d.ZAxis, radius);
                EnsureLayerAndApply(tr, doc.Database, circle, layer);
                ms.AppendEntity(circle);
                tr.AddNewlyCreatedDBObject(circle, true);
                res = SummarizeEntity(circle);
                try { ext = circle.GeometricExtents; } catch { }
                tr.Commit();
            }
            FocusOnExtents(doc, ext);
            NotifyAction(doc, $"+Circulo centro ({center.X:0.##},{center.Y:0.##}) R={radius:0.##}");
            return res;
        }

        private static object HandleDrawText(string text, Point3d pos, double height, double rotationDeg, string layer)
        {
            var doc = RequireDoc();
            Dictionary<string, object> res;
            Extents3d? ext = null;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var txt = new DBText
                {
                    TextString = text,
                    Position = pos,
                    Height = height,
                    Rotation = rotationDeg * Math.PI / 180.0,
                };
                EnsureLayerAndApply(tr, doc.Database, txt, layer);
                ms.AppendEntity(txt);
                tr.AddNewlyCreatedDBObject(txt, true);
                res = SummarizeEntity(txt);
                try { ext = txt.GeometricExtents; } catch { }
                tr.Commit();
            }
            FocusOnExtents(doc, ext);
            NotifyAction(doc, $"+Texto \"{text}\" em ({pos.X:0.##},{pos.Y:0.##})");
            return res;
        }

        private static ObjectId ResolveHandle(Database db, string handleStr)
        {
            if (string.IsNullOrWhiteSpace(handleStr))
                throw new ArgumentException("Handle nao informado.");
            var val = Convert.ToInt64(handleStr.Trim(), 16);
            var id = db.GetObjectId(false, new Handle(val), 0);
            if (id.IsNull || id.IsErased)
                throw new InvalidOperationException($"Entidade com handle '{handleStr}' nao encontrada ou apagada.");
            return id;
        }

        private static Dictionary<string, object> AppendNewEntity(Document doc, Entity ent, string layer, out Extents3d? ext)
        {
            Dictionary<string, object> res;
            ext = null;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                EnsureLayerAndApply(tr, doc.Database, ent, layer);
                ms.AppendEntity(ent);
                tr.AddNewlyCreatedDBObject(ent, true);
                res = SummarizeEntity(ent);
                try { ext = ent.GeometricExtents; } catch { }
                tr.Commit();
            }
            FocusOnExtents(doc, ext);
            return res;
        }

        private static object HandleDrawArc(Point3d center, double radius, double startAngleDeg, double endAngleDeg, string layer)
        {
            var doc = RequireDoc();
            var arc = new Arc(center, Vector3d.ZAxis, radius, startAngleDeg * Math.PI / 180.0, endAngleDeg * Math.PI / 180.0);
            var res = AppendNewEntity(doc, arc, layer, out _);
            NotifyAction(doc, $"+Arco centro ({center.X:0.##},{center.Y:0.##}) R={radius:0.##}");
            return res;
        }

        private static object HandleDrawEllipse(Point3d center, Vector3d majorAxis, double radiusRatio, string layer)
        {
            var doc = RequireDoc();
            if (majorAxis.Length < 1e-9)
                throw new ArgumentException("major_axis deve ter comprimento maior que zero.");
            double ratio = Math.Max(1e-6, Math.Min(1.0, radiusRatio));
            var ellipse = new Ellipse(center, Vector3d.ZAxis, majorAxis, ratio, 0.0, 2.0 * Math.PI);
            var res = AppendNewEntity(doc, ellipse, layer, out _);
            NotifyAction(doc, $"+Elipse centro ({center.X:0.##},{center.Y:0.##})");
            return res;
        }

        private static object HandleDrawSpline(List<Point3d> points, bool closed, string layer)
        {
            if (points.Count < 2) throw new ArgumentException("Spline precisa de pelo menos 2 pontos.");
            var doc = RequireDoc();
            var col = new Point3dCollection();
            foreach (var p in points) col.Add(p);
            if (closed && points[0].DistanceTo(points[points.Count - 1]) > 1e-6)
                col.Add(points[0]);
            var spline = new Spline(col, 3, 0.0);
            var res = AppendNewEntity(doc, spline, layer, out _);
            NotifyAction(doc, $"+Spline ({points.Count} pontos)");
            return res;
        }

        private static object HandleDrawMText(string text, Point3d pos, double width, double height, double rotationDeg, string layer)
        {
            var doc = RequireDoc();
            var mtxt = new MText
            {
                Contents = text,
                Location = pos,
                Width = width,
                TextHeight = height,
                Rotation = rotationDeg * Math.PI / 180.0,
            };
            var res = AppendNewEntity(doc, mtxt, layer, out _);
            NotifyAction(doc, $"+MText em ({pos.X:0.##},{pos.Y:0.##})");
            return res;
        }

        private static object HandleDrawHatch(List<string> boundaryHandles, string pattern, double scale, double angleDeg, string layer)
        {
            if (boundaryHandles.Count == 0)
                throw new ArgumentException("Parametro 'boundary_handles' obrigatorio.");
            var doc = RequireDoc();
            Dictionary<string, object> res;
            Extents3d? ext = null;
            string pat = string.IsNullOrWhiteSpace(pattern) ? "SOLID" : pattern;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var ids = new ObjectIdCollection();
                foreach (var h in boundaryHandles)
                    ids.Add(ResolveHandle(doc.Database, h));

                var hatch = new Hatch();
                EnsureLayerAndApply(tr, doc.Database, hatch, layer);
                ms.AppendEntity(hatch);
                tr.AddNewlyCreatedDBObject(hatch, true);

                hatch.SetHatchPattern(HatchPatternType.PreDefined, pat);
                hatch.PatternScale = scale > 0 ? scale : 1.0;
                hatch.PatternAngle = angleDeg * Math.PI / 180.0;
                hatch.Associative = true;
                hatch.AppendLoop(HatchLoopTypes.Outermost, ids);
                hatch.EvaluateHatch(true);

                res = SummarizeEntity(hatch);
                try { ext = hatch.GeometricExtents; } catch { }
                tr.Commit();
            }
            FocusOnExtents(doc, ext);
            NotifyAction(doc, $"+Hachura ({pat})");
            return res;
        }

        private static object HandleDrawDimension(string dimType, Point3d? p1, Point3d? p2, Point3d? textPos, Point3d? center, string layer)
        {
            var doc = RequireDoc();
            string kind = (dimType ?? "aligned").Trim().ToLowerInvariant();
            Dimension dim;
            switch (kind)
            {
                case "linear":
                case "rotated":
                    if (!p1.HasValue || !p2.HasValue) throw new ArgumentException("Dimensao linear requer p1 e p2.");
                    var tpLin = textPos ?? new Point3d((p1.Value.X + p2.Value.X) * 0.5, Math.Max(p1.Value.Y, p2.Value.Y) + 1.0, 0);
                    double rot = Math.Abs(p2.Value.Y - p1.Value.Y) > Math.Abs(p2.Value.X - p1.Value.X) && Math.Abs(tpLin.X - p1.Value.X) > 1e-3
                        ? Math.PI * 0.5
                        : 0.0;
                    dim = new RotatedDimension(rot, p1.Value, p2.Value, tpLin, "", doc.Database.Dimstyle);
                    break;
                case "radial":
                    if (!center.HasValue || !p1.HasValue) throw new ArgumentException("Dimensao radial requer center e p1.");
                    dim = new RadialDimension(center.Value, p1.Value, 1.0, "", doc.Database.Dimstyle);
                    break;
                case "diameter":
                    if (!p1.HasValue || !p2.HasValue) throw new ArgumentException("Dimensao diametro requer p1 e p2.");
                    dim = new DiametricDimension(p1.Value, p2.Value, 1.0, "", doc.Database.Dimstyle);
                    break;
                case "angular":
                    if (!center.HasValue || !p1.HasValue || !p2.HasValue) throw new ArgumentException("Dimensao angular requer center, p1 e p2.");
                    var tpAng = textPos ?? new Point3d((p1.Value.X + p2.Value.X) * 0.5, (p1.Value.Y + p2.Value.Y) * 0.5, 0);
                    dim = new Point3AngularDimension(center.Value, p1.Value, p2.Value, tpAng, "", doc.Database.Dimstyle);
                    break;
                default:
                    if (!p1.HasValue || !p2.HasValue) throw new ArgumentException("Dimensao alinhada requer p1 e p2.");
                    var tpAl = textPos ?? new Point3d((p1.Value.X + p2.Value.X) * 0.5, (p1.Value.Y + p2.Value.Y) * 0.5 + 1.0, 0);
                    dim = new AlignedDimension(p1.Value, p2.Value, tpAl, "", doc.Database.Dimstyle);
                    break;
            }
            var res = AppendNewEntity(doc, dim, layer, out _);
            NotifyAction(doc, $"+Cota ({kind})");
            return res;
        }

        private static object HandleInsertBlock(string blockNameOrPath, Point3d pos, List<double> scale, double rotationDeg, string layer)
        {
            var doc = RequireDoc();
            Dictionary<string, object> res;
            Extents3d? ext = null;
            string resolvedName = blockNameOrPath;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                ObjectId blockId;
                if (bt.Has(blockNameOrPath))
                {
                    blockId = bt[blockNameOrPath];
                }
                else if (File.Exists(blockNameOrPath))
                {
                    resolvedName = Path.GetFileNameWithoutExtension(blockNameOrPath);
                    if (bt.Has(resolvedName))
                    {
                        blockId = bt[resolvedName];
                    }
                    else
                    {
                        using var extDb = new Database(false, true);
                        extDb.ReadDwgFile(blockNameOrPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                        blockId = doc.Database.Insert(resolvedName, extDb, true);
                    }
                }
                else
                {
                    throw new InvalidOperationException($"Bloco '{blockNameOrPath}' nao encontrado no desenho nem como arquivo.");
                }

                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var sx = scale != null && scale.Count > 0 ? scale[0] : 1.0;
                var sy = scale != null && scale.Count > 1 ? scale[1] : sx;
                var sz = scale != null && scale.Count > 2 ? scale[2] : 1.0;
                var br = new BlockReference(pos, blockId)
                {
                    ScaleFactors = new Scale3d(sx, sy, sz),
                    Rotation = rotationDeg * Math.PI / 180.0,
                };
                EnsureLayerAndApply(tr, doc.Database, br, layer);
                ms.AppendEntity(br);
                tr.AddNewlyCreatedDBObject(br, true);
                res = SummarizeEntity(br);
                try { ext = br.GeometricExtents; } catch { }
                tr.Commit();
            }
            FocusOnExtents(doc, ext);
            NotifyAction(doc, $"+Bloco '{resolvedName}' em ({pos.X:0.##},{pos.Y:0.##})");
            return res;
        }

        private static object HandleDeleteEntities(List<string> handles)
        {
            var doc = RequireDoc();
            var deleted = new List<string>();
            var errors = new List<object>();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                foreach (var h in handles)
                {
                    try
                    {
                        var val = Convert.ToInt64(h, 16);
                        var id = doc.Database.GetObjectId(false, new Handle(val), 0);
                        var ent = tr.GetObject(id, OpenMode.ForWrite);
                        ent.Erase();
                        deleted.Add(h);
                    }
                    catch (System.Exception ex)
                    {
                        errors.Add(new Dictionary<string, object> { ["handle"] = h, ["error"] = ex.Message });
                    }
                }
                tr.Commit();
            }
            doc.Editor.UpdateScreen();
            if (deleted.Count > 0) NotifyAction(doc, $"-Apagadas {deleted.Count} entidade(s)");
            return new Dictionary<string, object> { ["deleted"] = deleted, ["errors"] = errors };
        }

        private static object HandleSendCommand(string command)
        {
            var doc = RequireDoc();
            var cmd = command.EndsWith("\n") || command.EndsWith(" ") ? command : command + " ";
            doc.SendStringToExecute(cmd, true, false, false);
            NotifyAction(doc, $"Comando: {command.Trim()}");
            return new Dictionary<string, object> { ["sent"] = command };
        }

        private static object HandleZoomExtents()
        {
            var doc = RequireDoc();
            doc.SendStringToExecute("._ZOOM _E ", true, false, false);
            return new Dictionary<string, object> { ["zoomed"] = "extents" };
        }

        private static void EnsureLinetypeExists(Transaction tr, Database db, string linetype)
        {
            if (string.IsNullOrWhiteSpace(linetype)) return;
            var ltt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
            if (ltt.Has(linetype)) return;
            try { db.LoadLineTypeFile(linetype, "zwcad.lin"); }
            catch
            {
                try { db.LoadLineTypeFile(linetype, "acad.lin"); } catch { }
            }
        }

        private static readonly int[] ValidLineWeights =
        {
            0, 5, 9, 13, 15, 18, 20, 25, 30, 35, 40, 50, 53, 60, 70, 80, 90, 100, 106, 120, 140, 158, 200, 211
        };

        private static LineWeight ParseLineWeight(object val)
        {
            if (val is string s)
            {
                string norm = s.Trim().ToLowerInvariant();
                if (norm == "bylayer") return LineWeight.ByLayer;
                if (norm == "byblock") return LineWeight.ByBlock;
                if (norm == "default") return LineWeight.ByLineWeightDefault;
            }
            double mm = Convert.ToDouble(val, CultureInfo.InvariantCulture);
            if (mm == -1) return LineWeight.ByLayer;
            if (mm == -2) return LineWeight.ByBlock;
            if (mm == -3) return LineWeight.ByLineWeightDefault;
            int hundredths = (int)Math.Round(mm * 100.0);
            int best = ValidLineWeights[0];
            int bestDiff = Math.Abs(hundredths - best);
            foreach (int lw in ValidLineWeights)
            {
                int diff = Math.Abs(hundredths - lw);
                if (diff < bestDiff)
                {
                    best = lw;
                    bestDiff = diff;
                }
            }
            return (LineWeight)best;
        }

        private static object HandleModifyEntity(string handle, string layer, int? color, string linetype, string text, double? radius, object lineweight, double? linetypeScale)
        {
            var doc = RequireDoc();
            Dictionary<string, object> res;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var id = ResolveHandle(doc.Database, handle);
                var ent = (Entity)tr.GetObject(id, OpenMode.ForWrite);
                if (!string.IsNullOrWhiteSpace(layer))
                    EnsureLayerAndApply(tr, doc.Database, ent, layer);
                if (color.HasValue)
                    ent.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)color.Value);
                if (!string.IsNullOrWhiteSpace(linetype))
                {
                    EnsureLinetypeExists(tr, doc.Database, linetype);
                    var ltt = (LinetypeTable)tr.GetObject(doc.Database.LinetypeTableId, OpenMode.ForRead);
                    if (ltt.Has(linetype)) ent.Linetype = linetype;
                }
                if (lineweight != null)
                    ent.LineWeight = ParseLineWeight(lineweight);
                if (linetypeScale.HasValue)
                    ent.LinetypeScale = linetypeScale.Value;
                if (text != null)
                {
                    if (ent is DBText dbt) dbt.TextString = text;
                    else if (ent is MText mt) mt.Contents = text;
                }
                if (radius.HasValue)
                {
                    if (ent is Circle c) c.Radius = radius.Value;
                    else if (ent is Arc a) a.Radius = radius.Value;
                }
                res = SummarizeEntity(ent);
                res["lineweight"] = ent.LineWeight.ToString();
                res["linetype_scale"] = Math.Round(ent.LinetypeScale, 4);
                tr.Commit();
            }
            doc.Editor.UpdateScreen();
            NotifyAction(doc, $"Entidade {handle} modificada");
            return res;
        }

        private static object HandleTransformEntities(List<string> handles, string operation, Point3d? basePoint, Point3d? toPoint, double angleDeg, double scaleFactor, Point3d? mirrorEnd, bool copy)
        {
            if (handles.Count == 0) throw new ArgumentException("Parametro 'handles' obrigatorio.");
            var doc = RequireDoc();
            var bp = basePoint ?? Point3d.Origin;
            string op = (operation ?? "move").Trim().ToLowerInvariant();
            Matrix3d mat;
            switch (op)
            {
                case "move":
                    var tp = toPoint ?? bp;
                    mat = Matrix3d.Displacement(tp - bp);
                    break;
                case "rotate":
                    mat = Matrix3d.Rotation(angleDeg * Math.PI / 180.0, Vector3d.ZAxis, bp);
                    break;
                case "scale":
                    mat = Matrix3d.Scaling(scaleFactor, bp);
                    break;
                case "mirror":
                    var me = mirrorEnd ?? new Point3d(bp.X + 1.0, bp.Y, bp.Z);
                    mat = Matrix3d.Mirroring(new Line3d(bp, me));
                    break;
                default:
                    throw new ArgumentException($"Operacao desconhecida: {operation}");
            }

            var affected = new List<object>();
            var errors = new List<object>();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                foreach (var h in handles)
                {
                    try
                    {
                        var id = ResolveHandle(doc.Database, h);
                        var ent = (Entity)tr.GetObject(id, copy ? OpenMode.ForRead : OpenMode.ForWrite);
                        if (copy)
                        {
                            var clone = (Entity)ent.Clone();
                            clone.TransformBy(mat);
                            ms.AppendEntity(clone);
                            tr.AddNewlyCreatedDBObject(clone, true);
                            affected.Add(SummarizeEntity(clone));
                        }
                        else
                        {
                            ent.TransformBy(mat);
                            affected.Add(SummarizeEntity(ent));
                        }
                    }
                    catch (System.Exception ex)
                    {
                        errors.Add(new Dictionary<string, object> { ["handle"] = h, ["error"] = ex.Message });
                    }
                }
                tr.Commit();
            }
            doc.Editor.UpdateScreen();
            NotifyAction(doc, $"Transform ({op}{(copy ? ", copia" : "")}): {affected.Count} entidade(s)");
            return new Dictionary<string, object> { ["operation"] = op, ["copy"] = copy, ["entities"] = affected, ["errors"] = errors };
        }

        private static object HandleCopyEntities(List<string> handles, Point3d fromPoint, Point3d toPoint)
        {
            return HandleTransformEntities(handles, "move", fromPoint, toPoint, 0.0, 1.0, null, true);
        }

        private static object HandleOffsetEntity(string handle, double distance)
        {
            var doc = RequireDoc();
            var created = new List<object>();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var id = ResolveHandle(doc.Database, handle);
                var ent = (Entity)tr.GetObject(id, OpenMode.ForRead);
                if (ent is not Curve curve)
                    throw new InvalidOperationException($"Entidade '{ent.GetType().Name}' nao suporta offset.");
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var offsets = curve.GetOffsetCurves(distance);
                foreach (DBObject obj in offsets)
                {
                    if (obj is Entity offEnt)
                    {
                        ms.AppendEntity(offEnt);
                        tr.AddNewlyCreatedDBObject(offEnt, true);
                        created.Add(SummarizeEntity(offEnt));
                    }
                }
                tr.Commit();
            }
            doc.Editor.UpdateScreen();
            NotifyAction(doc, $"Offset d={distance:0.##} em {handle}");
            return new Dictionary<string, object> { ["created"] = created };
        }

        private static object HandleExplodeEntity(string handle)
        {
            var doc = RequireDoc();
            var created = new List<object>();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var id = ResolveHandle(doc.Database, handle);
                var ent = (Entity)tr.GetObject(id, OpenMode.ForWrite);
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var objs = new DBObjectCollection();
                ent.Explode(objs);
                foreach (DBObject obj in objs)
                {
                    if (obj is Entity subEnt)
                    {
                        ms.AppendEntity(subEnt);
                        tr.AddNewlyCreatedDBObject(subEnt, true);
                        created.Add(SummarizeEntity(subEnt));
                    }
                }
                ent.Erase();
                tr.Commit();
            }
            doc.Editor.UpdateScreen();
            NotifyAction(doc, $"Explode {handle} -> {created.Count} entidade(s)");
            return new Dictionary<string, object> { ["exploded_handle"] = handle, ["created"] = created };
        }

        private static object HandleGetSelection()
        {
            var doc = RequireDoc();
            var results = new List<object>();
            var psr = doc.Editor.SelectImplied();
            if (psr.Status == ZwSoft.ZwCAD.EditorInput.PromptStatus.OK && psr.Value != null)
            {
                using (doc.LockDocument())
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    foreach (ObjectId id in psr.Value.GetObjectIds())
                    {
                        if (tr.GetObject(id, OpenMode.ForRead) is Entity ent)
                            results.Add(SummarizeEntity(ent));
                    }
                    tr.Commit();
                }
            }
            return new Dictionary<string, object> { ["count"] = results.Count, ["entities"] = results };
        }

        private static object HandleSetSelection(List<string> handles)
        {
            var doc = RequireDoc();
            var ids = new List<ObjectId>();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                foreach (var h in handles)
                    ids.Add(ResolveHandle(doc.Database, h));
                tr.Commit();
            }
            doc.Editor.SetImpliedSelection(ids.ToArray());
            doc.Editor.UpdateScreen();
            return new Dictionary<string, object> { ["selected_count"] = ids.Count };
        }

        private static object HandleGetEntityProperties(string handle)
        {
            var doc = RequireDoc();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var id = ResolveHandle(doc.Database, handle);
                var ent = (Entity)tr.GetObject(id, OpenMode.ForRead);
                var d = SummarizeEntity(ent);
                d["color_index"] = ent.ColorIndex;
                d["linetype"] = ent.Linetype;
                d["lineweight"] = ent.LineWeight.ToString();
                try
                {
                    var ext = ent.GeometricExtents;
                    d["extents_min"] = new[] { ext.MinPoint.X, ext.MinPoint.Y, ext.MinPoint.Z };
                    d["extents_max"] = new[] { ext.MaxPoint.X, ext.MaxPoint.Y, ext.MaxPoint.Z };
                }
                catch { }
                if (ent is Curve cv)
                {
                    d["closed"] = cv.Closed;
                    try { d["area"] = Math.Round(cv.Area, 6); } catch { }
                }
                if (ent is BlockReference br && br.AttributeCollection.Count > 0)
                {
                    var attrs = new Dictionary<string, object>();
                    foreach (ObjectId attId in br.AttributeCollection)
                    {
                        if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att)
                            attrs[att.Tag] = att.TextString;
                    }
                    d["attributes"] = attrs;
                }
                tr.Commit();
                return d;
            }
        }

        private static object HandleMeasureEntities(List<string> handles, Point3d? p1, Point3d? p2)
        {
            var doc = RequireDoc();
            var res = new Dictionary<string, object>();
            if (p1.HasValue && p2.HasValue)
            {
                var diff = p2.Value - p1.Value;
                res["distance"] = Math.Round(diff.Length, 6);
                res["dx"] = Math.Round(diff.X, 6);
                res["dy"] = Math.Round(diff.Y, 6);
                res["dz"] = Math.Round(diff.Z, 6);
                res["angle_deg"] = Math.Round(Math.Atan2(diff.Y, diff.X) * 180.0 / Math.PI, 4);
            }
            if (handles.Count > 0)
            {
                double totalLen = 0.0, totalArea = 0.0;
                Extents3d? combined = null;
                var items = new List<object>();
                using (doc.LockDocument())
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    foreach (var h in handles)
                    {
                        var id = ResolveHandle(doc.Database, h);
                        var ent = (Entity)tr.GetObject(id, OpenMode.ForRead);
                        var item = new Dictionary<string, object> { ["handle"] = h, ["type"] = ent.GetType().Name };
                        if (ent is Curve cv)
                        {
                            try
                            {
                                double len = cv.GetDistanceAtParameter(cv.EndParam) - cv.GetDistanceAtParameter(cv.StartParam);
                                item["length"] = Math.Round(len, 6);
                                totalLen += len;
                            }
                            catch { }
                            try
                            {
                                double ar = cv.Area;
                                item["area"] = Math.Round(ar, 6);
                                totalArea += ar;
                            }
                            catch { }
                        }
                        else if (ent is Hatch ht)
                        {
                            try
                            {
                                double ar = ht.Area;
                                item["area"] = Math.Round(ar, 6);
                                totalArea += ar;
                            }
                            catch { }
                        }
                        try
                        {
                            var ext = ent.GeometricExtents;
                            if (!combined.HasValue) combined = ext;
                            else
                            {
                                var c = combined.Value;
                                c.AddExtents(ext);
                                combined = c;
                            }
                        }
                        catch { }
                        items.Add(item);
                    }
                    tr.Commit();
                }
                res["items"] = items;
                res["total_length"] = Math.Round(totalLen, 6);
                res["total_area"] = Math.Round(totalArea, 6);
                if (combined.HasValue)
                {
                    res["bounds_min"] = new[] { combined.Value.MinPoint.X, combined.Value.MinPoint.Y, combined.Value.MinPoint.Z };
                    res["bounds_max"] = new[] { combined.Value.MaxPoint.X, combined.Value.MaxPoint.Y, combined.Value.MaxPoint.Z };
                }
            }
            return res;
        }

        private static object HandleListBlocks()
        {
            var doc = RequireDoc();
            var blocks = new List<object>();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                foreach (ObjectId id in bt)
                {
                    var btr = (BlockTableRecord)tr.GetObject(id, OpenMode.ForRead);
                    if (btr.IsLayout || btr.IsAnonymous) continue;
                    int entCount = 0;
                    var attrTags = new List<string>();
                    foreach (ObjectId eid in btr)
                    {
                        entCount++;
                        if (tr.GetObject(eid, OpenMode.ForRead) is AttributeDefinition ad)
                            attrTags.Add(ad.Tag);
                    }
                    blocks.Add(new Dictionary<string, object>
                    {
                        ["name"] = btr.Name,
                        ["entities_count"] = entCount,
                        ["attribute_tags"] = attrTags,
                    });
                }
                tr.Commit();
            }
            return new Dictionary<string, object> { ["count"] = blocks.Count, ["blocks"] = blocks };
        }

        private static object HandleManageLayer(string name, bool? on, bool? freeze, bool? lockFlag, int? color, string linetype, bool delete, object lineweight, bool? plot, string description)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");
            var doc = RequireDoc();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var lt = (LayerTable)tr.GetObject(doc.Database.LayerTableId, OpenMode.ForRead);
                if (!lt.Has(name)) throw new InvalidOperationException($"Layer '{name}' nao encontrado.");
                var id = lt[name];
                var lyr = (LayerTableRecord)tr.GetObject(id, OpenMode.ForWrite);
                if (delete)
                {
                    if (string.Equals(name, "0", StringComparison.OrdinalIgnoreCase) || id == doc.Database.Clayer)
                        throw new InvalidOperationException("Nao e possivel apagar o layer '0' ou o layer ativo.");
                    lyr.Erase();
                    tr.Commit();
                    NotifyAction(doc, $"Layer '{name}' apagado");
                    return new Dictionary<string, object> { ["name"] = name, ["deleted"] = true };
                }
                if (on.HasValue) lyr.IsOff = !on.Value;
                if (freeze.HasValue && id != doc.Database.Clayer) lyr.IsFrozen = freeze.Value;
                if (lockFlag.HasValue) lyr.IsLocked = lockFlag.Value;
                if (color.HasValue) lyr.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)color.Value);
                if (lineweight != null) lyr.LineWeight = ParseLineWeight(lineweight);
                if (plot.HasValue) lyr.IsPlottable = plot.Value;
                if (description != null) lyr.Description = description;
                if (!string.IsNullOrWhiteSpace(linetype))
                {
                    EnsureLinetypeExists(tr, doc.Database, linetype);
                    var ltt = (LinetypeTable)tr.GetObject(doc.Database.LinetypeTableId, OpenMode.ForRead);
                    if (ltt.Has(linetype)) lyr.LinetypeObjectId = ltt[linetype];
                }
                var res = new Dictionary<string, object>
                {
                    ["name"] = lyr.Name,
                    ["color"] = lyr.Color.ColorIndex,
                    ["layer_on"] = !lyr.IsOff,
                    ["freeze"] = lyr.IsFrozen,
                    ["lock"] = lyr.IsLocked,
                    ["lineweight"] = lyr.LineWeight.ToString(),
                    ["plot"] = lyr.IsPlottable,
                    ["description"] = lyr.Description,
                    ["current"] = id == doc.Database.Clayer,
                };
                tr.Commit();
                doc.Editor.UpdateScreen();
                return res;
            }
        }

        private static object HandleZoomEntities(List<string> handles, Point3d? minPt, Point3d? maxPt)
        {
            var doc = RequireDoc();
            Extents3d? target = null;
            if (minPt.HasValue && maxPt.HasValue)
            {
                target = new Extents3d(minPt.Value, maxPt.Value);
            }
            else if (handles.Count > 0)
            {
                using (doc.LockDocument())
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    foreach (var h in handles)
                    {
                        var id = ResolveHandle(doc.Database, h);
                        if (tr.GetObject(id, OpenMode.ForRead) is Entity ent)
                        {
                            try
                            {
                                var ext = ent.GeometricExtents;
                                if (!target.HasValue) target = ext;
                                else
                                {
                                    var c = target.Value;
                                    c.AddExtents(ext);
                                    target = c;
                                }
                            }
                            catch { }
                        }
                    }
                    tr.Commit();
                }
            }
            if (!target.HasValue) return HandleZoomExtents();
            var view = doc.Editor.GetCurrentView();
            double w = Math.Max(target.Value.MaxPoint.X - target.Value.MinPoint.X, 2.0) * 1.3;
            double hgt = Math.Max(target.Value.MaxPoint.Y - target.Value.MinPoint.Y, 2.0) * 1.3;
            view.CenterPoint = new Point2d(
                (target.Value.MinPoint.X + target.Value.MaxPoint.X) * 0.5,
                (target.Value.MinPoint.Y + target.Value.MaxPoint.Y) * 0.5);
            view.Width = w;
            view.Height = hgt;
            doc.Editor.SetCurrentView(view);
            doc.Editor.UpdateScreen();
            return new Dictionary<string, object> { ["zoomed"] = "entities", ["width"] = w, ["height"] = hgt };
        }

        private static object HandleGetDrawingInfo()
        {
            var doc = RequireDoc();
            var db = doc.Database;
            var layouts = new List<string>();
            int msCount = 0, layersCount = 0, blocksCount = 0;
            string activeLayer;
            using (doc.LockDocument())
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                foreach (ObjectId _ in ms) msCount++;
                foreach (ObjectId bid in bt)
                {
                    var btr = (BlockTableRecord)tr.GetObject(bid, OpenMode.ForRead);
                    if (!btr.IsLayout && !btr.IsAnonymous) blocksCount++;
                }
                var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                foreach (ObjectId _ in lt) layersCount++;
                var lyr = (LayerTableRecord)tr.GetObject(db.Clayer, OpenMode.ForRead);
                activeLayer = lyr.Name;
                var layoutDict = (DBDictionary)tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead);
                foreach (DBDictionaryEntry entry in layoutDict)
                    layouts.Add(entry.Key);
                tr.Commit();
            }
            return new Dictionary<string, object>
            {
                ["name"] = Path.GetFileName(doc.Name),
                ["full_name"] = doc.Name,
                ["insunits"] = db.Insunits.ToString(),
                ["limmin"] = new[] { db.Limmin.X, db.Limmin.Y },
                ["limmax"] = new[] { db.Limmax.X, db.Limmax.Y },
                ["extmin"] = new[] { db.Extmin.X, db.Extmin.Y, db.Extmin.Z },
                ["extmax"] = new[] { db.Extmax.X, db.Extmax.Y, db.Extmax.Z },
                ["active_layer"] = activeLayer,
                ["modelspace_count"] = msCount,
                ["layers_count"] = layersCount,
                ["blocks_count"] = blocksCount,
                ["layouts"] = layouts,
            };
        }

        private static object HandleUndo(int steps)
        {
            var doc = RequireDoc();
            int n = Math.Max(1, steps);
            doc.SendStringToExecute($"._UNDO {n} ", true, false, false);
            NotifyAction(doc, $"Undo ({n})");
            return new Dictionary<string, object> { ["undone_steps"] = n };
        }

        private static object HandleRedo(int steps)
        {
            var doc = RequireDoc();
            int n = Math.Max(1, steps);
            for (int i = 0; i < n; i++)
                doc.SendStringToExecute("._REDO ", true, false, false);
            NotifyAction(doc, $"Redo ({n})");
            return new Dictionary<string, object> { ["redone_steps"] = n };
        }

        private static object HandlePurge()
        {
            var doc = RequireDoc();
            int purgedCount = 0;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                for (int pass = 0; pass < 3; pass++)
                {
                    var ids = new ObjectIdCollection();
                    var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                    foreach (ObjectId id in bt) ids.Add(id);
                    var lt = (LayerTable)tr.GetObject(doc.Database.LayerTableId, OpenMode.ForRead);
                    foreach (ObjectId id in lt) ids.Add(id);
                    var ltt = (LinetypeTable)tr.GetObject(doc.Database.LinetypeTableId, OpenMode.ForRead);
                    foreach (ObjectId id in ltt) ids.Add(id);
                    var tst = (TextStyleTable)tr.GetObject(doc.Database.TextStyleTableId, OpenMode.ForRead);
                    foreach (ObjectId id in tst) ids.Add(id);
                    var dst = (DimStyleTable)tr.GetObject(doc.Database.DimStyleTableId, OpenMode.ForRead);
                    foreach (ObjectId id in dst) ids.Add(id);

                    doc.Database.Purge(ids);
                    if (ids.Count == 0) break;
                    foreach (ObjectId id in ids)
                    {
                        try
                        {
                            var obj = tr.GetObject(id, OpenMode.ForWrite);
                            obj.Erase();
                            purgedCount++;
                        }
                        catch { }
                    }
                }
                tr.Commit();
            }
            NotifyAction(doc, $"Purge: {purgedCount} item(ns) removido(s)");
            return new Dictionary<string, object> { ["purged_count"] = purgedCount };
        }

        private static object HandleDraw3dPolyline(List<Point3d> points, bool closed, string layer, int? color)
        {
            if (points.Count < 2) throw new ArgumentException("Polyline3d precisa de pelo menos 2 pontos.");
            var doc = RequireDoc();
            var col = new Point3dCollection();
            foreach (var p in points) col.Add(p);
            var pl3d = new Polyline3d(Poly3dType.SimplePoly, col, closed);
            if (color.HasValue)
                pl3d.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)color.Value);
            var res = AppendNewEntity(doc, pl3d, layer, out _);
            NotifyAction(doc, $"+3DPolyline ({points.Count} pontos)");
            return res;
        }

        private static object HandleExtrude(List<string> handles, double height, double taperAngleDeg, string pathHandle, bool deleteProfile, string layer)
        {
            if (handles.Count == 0) throw new ArgumentException("Parametro 'handles' obrigatorio.");
            var doc = RequireDoc();
            var created = new List<object>();
            double taperRad = taperAngleDeg * Math.PI / 180.0;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                Curve pathCurve = null;
                if (!string.IsNullOrWhiteSpace(pathHandle))
                {
                    var pid = ResolveHandle(doc.Database, pathHandle);
                    pathCurve = tr.GetObject(pid, OpenMode.ForRead) as Curve
                        ?? throw new InvalidOperationException("path_handle nao e uma curva valida.");
                }

                var profileIds = new List<ObjectId>();
                var curves = new DBObjectCollection();
                foreach (var h in handles)
                {
                    var id = ResolveHandle(doc.Database, h);
                    profileIds.Add(id);
                    var ent = tr.GetObject(id, OpenMode.ForRead);
                    if (ent is Region)
                    {
                        var solid = new Solid3d();
                        if (pathCurve != null) solid.ExtrudeAlongPath((Region)ent, pathCurve, taperRad);
                        else solid.Extrude((Region)ent, height, taperRad);
                        EnsureLayerAndApply(tr, doc.Database, solid, layer);
                        ms.AppendEntity(solid);
                        tr.AddNewlyCreatedDBObject(solid, true);
                        created.Add(SummarizeEntity(solid));
                    }
                    else
                    {
                        curves.Add(ent);
                    }
                }

                if (curves.Count > 0)
                {
                    var regions = Region.CreateFromCurves(curves);
                    foreach (DBObject obj in regions)
                    {
                        if (obj is Region reg)
                        {
                            using (reg)
                            {
                                var solid = new Solid3d();
                                if (pathCurve != null) solid.ExtrudeAlongPath(reg, pathCurve, taperRad);
                                else solid.Extrude(reg, height, taperRad);
                                EnsureLayerAndApply(tr, doc.Database, solid, layer);
                                ms.AppendEntity(solid);
                                tr.AddNewlyCreatedDBObject(solid, true);
                                created.Add(SummarizeEntity(solid));
                            }
                        }
                    }
                }

                if (deleteProfile)
                {
                    foreach (var pid in profileIds)
                    {
                        var ent = tr.GetObject(pid, OpenMode.ForWrite);
                        if (!ent.IsErased) ent.Erase();
                    }
                }
                tr.Commit();
            }
            doc.Editor.UpdateScreen();
            NotifyAction(doc, $"+Extrude: {created.Count} solido(s)");
            return new Dictionary<string, object> { ["created"] = created };
        }

        private static object HandleCreate3dSolid(string shape, Point3d center, double width, double length, double height, double radius, double topRadius, double tubeRadius, string layer)
        {
            var doc = RequireDoc();
            var solid = new Solid3d();
            string kind = (shape ?? "box").Trim().ToLowerInvariant();
            switch (kind)
            {
                case "box":
                    solid.CreateBox(length, width, height);
                    break;
                case "cylinder":
                    solid.CreateFrustum(height, radius, radius, radius);
                    break;
                case "cone":
                    solid.CreateFrustum(height, radius, radius, Math.Max(0.0, topRadius));
                    break;
                case "sphere":
                    solid.CreateSphere(radius);
                    break;
                case "wedge":
                    solid.CreateWedge(length, width, height);
                    break;
                case "torus":
                    solid.CreateTorus(radius, tubeRadius);
                    break;
                default:
                    throw new ArgumentException($"Forma 3D desconhecida: {shape}");
            }
            if (center != Point3d.Origin)
                solid.TransformBy(Matrix3d.Displacement(center - Point3d.Origin));
            var res = AppendNewEntity(doc, solid, layer, out _);
            NotifyAction(doc, $"+Solido 3D ({kind})");
            return res;
        }

        private static object HandleBoolean3d(string operation, string targetHandle, List<string> toolHandles)
        {
            if (string.IsNullOrWhiteSpace(targetHandle) || toolHandles.Count == 0)
                throw new ArgumentException("Parametros 'target_handle' e 'tool_handles' obrigatorios.");
            var doc = RequireDoc();
            string op = (operation ?? "union").Trim().ToLowerInvariant();
            BooleanOperationType opType = op switch
            {
                "subtract" => BooleanOperationType.BoolSubtract,
                "intersect" => BooleanOperationType.BoolIntersect,
                _ => BooleanOperationType.BoolUnite,
            };
            Dictionary<string, object> res;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var targetId = ResolveHandle(doc.Database, targetHandle);
                var target = tr.GetObject(targetId, OpenMode.ForWrite) as Solid3d
                    ?? throw new InvalidOperationException("target_handle nao e um Solid3d.");
                foreach (var th in toolHandles)
                {
                    var toolId = ResolveHandle(doc.Database, th);
                    var tool = tr.GetObject(toolId, OpenMode.ForWrite) as Solid3d
                        ?? throw new InvalidOperationException($"tool_handle '{th}' nao e um Solid3d.");
                    target.BooleanOperation(opType, tool);
                    if (!tool.IsErased) tool.Erase();
                }
                res = SummarizeEntity(target);
                tr.Commit();
            }
            doc.Editor.UpdateScreen();
            NotifyAction(doc, $"Booleana 3D ({op}) em {targetHandle}");
            return res;
        }

        private static object HandleManageUcs(string action, string name, Point3d? origin, Point3d? xAxisPt, Point3d? yAxisPt)
        {
            var doc = RequireDoc();
            string act = (action ?? "get").Trim().ToLowerInvariant();
            switch (act)
            {
                case "world":
                    doc.Editor.CurrentUserCoordinateSystem = Matrix3d.Identity;
                    doc.Editor.UpdateScreen();
                    return new Dictionary<string, object> { ["ucs"] = "WORLD" };
                case "list":
                {
                    var list = new List<object>();
                    using (doc.LockDocument())
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        var ut = (UcsTable)tr.GetObject(doc.Database.UcsTableId, OpenMode.ForRead);
                        foreach (ObjectId id in ut)
                        {
                            var u = (UcsTableRecord)tr.GetObject(id, OpenMode.ForRead);
                            list.Add(new Dictionary<string, object>
                            {
                                ["name"] = u.Name,
                                ["origin"] = new[] { u.Origin.X, u.Origin.Y, u.Origin.Z },
                                ["x_axis"] = new[] { u.XAxis.X, u.XAxis.Y, u.XAxis.Z },
                                ["y_axis"] = new[] { u.YAxis.X, u.YAxis.Y, u.YAxis.Z },
                            });
                        }
                        tr.Commit();
                    }
                    return new Dictionary<string, object> { ["count"] = list.Count, ["ucs_list"] = list };
                }
                case "save":
                {
                    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio para salvar UCS.");
                    var cs = doc.Editor.CurrentUserCoordinateSystem.CoordinateSystem3d;
                    var org = origin ?? cs.Origin;
                    var xv = xAxisPt.HasValue ? new Vector3d(xAxisPt.Value.X, xAxisPt.Value.Y, xAxisPt.Value.Z).GetNormal() : cs.Xaxis;
                    var yv = yAxisPt.HasValue ? new Vector3d(yAxisPt.Value.X, yAxisPt.Value.Y, yAxisPt.Value.Z).GetNormal() : cs.Yaxis;
                    using (doc.LockDocument())
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        var ut = (UcsTable)tr.GetObject(doc.Database.UcsTableId, OpenMode.ForRead);
                        UcsTableRecord rec;
                        if (ut.Has(name))
                        {
                            rec = (UcsTableRecord)tr.GetObject(ut[name], OpenMode.ForWrite);
                        }
                        else
                        {
                            ut.UpgradeOpen();
                            rec = new UcsTableRecord { Name = name };
                            ut.Add(rec);
                            tr.AddNewlyCreatedDBObject(rec, true);
                        }
                        rec.Origin = org;
                        rec.XAxis = xv;
                        rec.YAxis = yv;
                        tr.Commit();
                    }
                    return new Dictionary<string, object> { ["saved"] = name };
                }
                case "set":
                {
                    Point3d org;
                    Vector3d xv, yv;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        using (doc.LockDocument())
                        using (var tr = doc.Database.TransactionManager.StartTransaction())
                        {
                            var ut = (UcsTable)tr.GetObject(doc.Database.UcsTableId, OpenMode.ForRead);
                            if (!ut.Has(name)) throw new InvalidOperationException($"UCS '{name}' nao encontrado.");
                            var rec = (UcsTableRecord)tr.GetObject(ut[name], OpenMode.ForRead);
                            org = rec.Origin;
                            xv = rec.XAxis;
                            yv = rec.YAxis;
                            tr.Commit();
                        }
                    }
                    else
                    {
                        org = origin ?? Point3d.Origin;
                        xv = xAxisPt.HasValue ? new Vector3d(xAxisPt.Value.X, xAxisPt.Value.Y, xAxisPt.Value.Z).GetNormal() : Vector3d.XAxis;
                        yv = yAxisPt.HasValue ? new Vector3d(yAxisPt.Value.X, yAxisPt.Value.Y, yAxisPt.Value.Z).GetNormal() : Vector3d.YAxis;
                    }
                    var zv = xv.CrossProduct(yv).GetNormal();
                    doc.Editor.CurrentUserCoordinateSystem = Matrix3d.AlignCoordinateSystem(
                        Point3d.Origin, Vector3d.XAxis, Vector3d.YAxis, Vector3d.ZAxis,
                        org, xv, yv, zv);
                    doc.Editor.UpdateScreen();
                    return new Dictionary<string, object>
                    {
                        ["origin"] = new[] { org.X, org.Y, org.Z },
                        ["x_axis"] = new[] { xv.X, xv.Y, xv.Z },
                        ["y_axis"] = new[] { yv.X, yv.Y, yv.Z },
                    };
                }
                default:
                {
                    var cs = doc.Editor.CurrentUserCoordinateSystem.CoordinateSystem3d;
                    return new Dictionary<string, object>
                    {
                        ["ucsname"] = ZwApp.GetSystemVariable("UCSNAME")?.ToString() ?? "",
                        ["origin"] = new[] { cs.Origin.X, cs.Origin.Y, cs.Origin.Z },
                        ["x_axis"] = new[] { cs.Xaxis.X, cs.Xaxis.Y, cs.Xaxis.Z },
                        ["y_axis"] = new[] { cs.Yaxis.X, cs.Yaxis.Y, cs.Yaxis.Z },
                        ["z_axis"] = new[] { cs.Zaxis.X, cs.Zaxis.Y, cs.Zaxis.Z },
                    };
                }
            }
        }

        private static object HandleManageViews(string action, string name, string preset, Point3d? direction, string visualStyle)
        {
            var doc = RequireDoc();
            string act = (action ?? "list").Trim().ToLowerInvariant();
            switch (act)
            {
                case "list":
                {
                    var views = new List<object>();
                    using (doc.LockDocument())
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        var vt = (ViewTable)tr.GetObject(doc.Database.ViewTableId, OpenMode.ForRead);
                        foreach (ObjectId id in vt)
                        {
                            var v = (ViewTableRecord)tr.GetObject(id, OpenMode.ForRead);
                            views.Add(new Dictionary<string, object>
                            {
                                ["name"] = v.Name,
                                ["center_point"] = new[] { v.CenterPoint.X, v.CenterPoint.Y },
                                ["view_direction"] = new[] { v.ViewDirection.X, v.ViewDirection.Y, v.ViewDirection.Z },
                                ["width"] = Math.Round(v.Width, 4),
                                ["height"] = Math.Round(v.Height, 4),
                            });
                        }
                        tr.Commit();
                    }
                    return new Dictionary<string, object> { ["count"] = views.Count, ["views"] = views };
                }
                case "save":
                {
                    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");
                    var cur = doc.Editor.GetCurrentView();
                    using (doc.LockDocument())
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        var vt = (ViewTable)tr.GetObject(doc.Database.ViewTableId, OpenMode.ForRead);
                        ViewTableRecord vtr;
                        if (vt.Has(name))
                            vtr = (ViewTableRecord)tr.GetObject(vt[name], OpenMode.ForWrite);
                        else
                        {
                            vt.UpgradeOpen();
                            vtr = new ViewTableRecord { Name = name };
                            vt.Add(vtr);
                            tr.AddNewlyCreatedDBObject(vtr, true);
                        }
                        vtr.CenterPoint = cur.CenterPoint;
                        vtr.ViewDirection = cur.ViewDirection;
                        vtr.Target = cur.Target;
                        vtr.Width = cur.Width;
                        vtr.Height = cur.Height;
                        tr.Commit();
                    }
                    return new Dictionary<string, object> { ["saved"] = name };
                }
                case "restore":
                {
                    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");
                    using (doc.LockDocument())
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        var vt = (ViewTable)tr.GetObject(doc.Database.ViewTableId, OpenMode.ForRead);
                        if (!vt.Has(name)) throw new InvalidOperationException($"Vista '{name}' nao encontrada.");
                        var vtr = (ViewTableRecord)tr.GetObject(vt[name], OpenMode.ForRead);
                        doc.Editor.SetCurrentView(vtr);
                        tr.Commit();
                    }
                    doc.Editor.UpdateScreen();
                    return new Dictionary<string, object> { ["restored"] = name };
                }
                case "delete":
                {
                    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");
                    using (doc.LockDocument())
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        var vt = (ViewTable)tr.GetObject(doc.Database.ViewTableId, OpenMode.ForRead);
                        if (!vt.Has(name)) throw new InvalidOperationException($"Vista '{name}' nao encontrada.");
                        var vtr = (ViewTableRecord)tr.GetObject(vt[name], OpenMode.ForWrite);
                        vtr.Erase();
                        tr.Commit();
                    }
                    return new Dictionary<string, object> { ["deleted"] = name };
                }
                case "set_preset":
                {
                    var view = doc.Editor.GetCurrentView();
                    Vector3d dir;
                    if (direction.HasValue)
                    {
                        dir = new Vector3d(direction.Value.X, direction.Value.Y, direction.Value.Z);
                    }
                    else
                    {
                        string p = (preset ?? "top").Trim().ToLowerInvariant();
                        dir = p switch
                        {
                            "bottom" => new Vector3d(0, 0, -1),
                            "front" => new Vector3d(0, -1, 0),
                            "back" => new Vector3d(0, 1, 0),
                            "left" => new Vector3d(-1, 0, 0),
                            "right" => new Vector3d(1, 0, 0),
                            "sw_iso" => new Vector3d(-1, -1, 1),
                            "se_iso" => new Vector3d(1, -1, 1),
                            "ne_iso" => new Vector3d(1, 1, 1),
                            "nw_iso" => new Vector3d(-1, 1, 1),
                            _ => new Vector3d(0, 0, 1),
                        };
                    }
                    if (dir.Length > 1e-9)
                    {
                        view.ViewDirection = dir.GetNormal();
                        doc.Editor.SetCurrentView(view);
                        doc.Editor.UpdateScreen();
                    }
                    if (!string.IsNullOrWhiteSpace(visualStyle))
                        doc.SendStringToExecute($"._VSCURRENT {visualStyle.Trim()} ", true, false, false);
                    return new Dictionary<string, object>
                    {
                        ["preset"] = preset ?? "custom",
                        ["direction"] = new[] { view.ViewDirection.X, view.ViewDirection.Y, view.ViewDirection.Z },
                        ["visual_style"] = visualStyle,
                    };
                }
                default:
                    throw new ArgumentException($"Acao desconhecida em manage_views: {action}");
            }
        }

        private static object HandleManageViewports(string action, string layoutName, Point3d? center, double? width, double? height, string handle, double? customScale, string standardScale, bool? locked, bool? on, Point3d? viewDir, Point3d? viewCenter)
        {
            var doc = RequireDoc();
            string act = (action ?? "list").Trim().ToLowerInvariant();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                if (act == "list")
                {
                    var list = new List<object>();
                    var layoutDict = (DBDictionary)tr.GetObject(doc.Database.LayoutDictionaryId, OpenMode.ForRead);
                    foreach (DBDictionaryEntry entry in layoutDict)
                    {
                        if (string.Equals(entry.Key, "Model", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.IsNullOrWhiteSpace(layoutName) && !string.Equals(entry.Key, layoutName, StringComparison.OrdinalIgnoreCase)) continue;
                        var lyt = (Layout)tr.GetObject(entry.Value, OpenMode.ForRead);
                        var btr = (BlockTableRecord)tr.GetObject(lyt.BlockTableRecordId, OpenMode.ForRead);
                        foreach (ObjectId eid in btr)
                        {
                            if (tr.GetObject(eid, OpenMode.ForRead) is Viewport vp)
                            {
                                var d = SummarizeEntity(vp);
                                d["layout"] = entry.Key;
                                d["is_overall"] = vp.Number == 1;
                                list.Add(d);
                            }
                        }
                    }
                    tr.Commit();
                    return new Dictionary<string, object> { ["count"] = list.Count, ["viewports"] = list };
                }

                if (act == "create")
                {
                    string targetLayout = layoutName;
                    var layoutDict = (DBDictionary)tr.GetObject(doc.Database.LayoutDictionaryId, OpenMode.ForRead);
                    if (string.IsNullOrWhiteSpace(targetLayout))
                    {
                        foreach (DBDictionaryEntry entry in layoutDict)
                        {
                            if (!string.Equals(entry.Key, "Model", StringComparison.OrdinalIgnoreCase))
                            {
                                targetLayout = entry.Key;
                                break;
                            }
                        }
                    }
                    if (string.IsNullOrWhiteSpace(targetLayout) || !layoutDict.Contains(targetLayout))
                        throw new InvalidOperationException($"Layout '{targetLayout}' nao encontrado.");

                    var lyt = (Layout)tr.GetObject(layoutDict.GetAt(targetLayout), OpenMode.ForRead);
                    var btr = (BlockTableRecord)tr.GetObject(lyt.BlockTableRecordId, OpenMode.ForWrite);
                    var vp = new Viewport
                    {
                        CenterPoint = center ?? new Point3d(100, 100, 0),
                        Width = width ?? 150.0,
                        Height = height ?? 100.0,
                    };
                    btr.AppendEntity(vp);
                    tr.AddNewlyCreatedDBObject(vp, true);
                    vp.On = on ?? true;
                    if (customScale.HasValue) vp.CustomScale = customScale.Value;
                    if (locked.HasValue) vp.Locked = locked.Value;
                    if (viewDir.HasValue) vp.ViewDirection = new Vector3d(viewDir.Value.X, viewDir.Value.Y, viewDir.Value.Z);
                    if (viewCenter.HasValue) vp.ViewCenter = new Point2d(viewCenter.Value.X, viewCenter.Value.Y);
                    var res = SummarizeEntity(vp);
                    res["layout"] = targetLayout;
                    tr.Commit();
                    return res;
                }

                if (act == "configure")
                {
                    var id = ResolveHandle(doc.Database, handle);
                    var vp = tr.GetObject(id, OpenMode.ForWrite) as Viewport
                        ?? throw new InvalidOperationException("Handle nao pertence a um Viewport.");
                    if (center.HasValue) vp.CenterPoint = center.Value;
                    if (width.HasValue) vp.Width = width.Value;
                    if (height.HasValue) vp.Height = height.Value;
                    if (customScale.HasValue) vp.CustomScale = customScale.Value;
                    if (locked.HasValue) vp.Locked = locked.Value;
                    if (on.HasValue) vp.On = on.Value;
                    if (viewDir.HasValue) vp.ViewDirection = new Vector3d(viewDir.Value.X, viewDir.Value.Y, viewDir.Value.Z);
                    if (viewCenter.HasValue) vp.ViewCenter = new Point2d(viewCenter.Value.X, viewCenter.Value.Y);
                    var res = SummarizeEntity(vp);
                    tr.Commit();
                    doc.Editor.UpdateScreen();
                    return res;
                }

                throw new ArgumentException($"Acao desconhecida em manage_viewports: {action}");
            }
        }

        private static object HandleManageScales(string action, string name, double paperUnits, double drawingUnits)
        {
            var doc = RequireDoc();
            var ocm = doc.Database.ObjectContextManager;
            var occ = ocm?.GetContextCollection("ACDB_ANNOTATIONSCALES")
                ?? throw new InvalidOperationException("Colecao de escalas de anotacao indisponivel.");
            string act = (action ?? "list").Trim().ToLowerInvariant();
            switch (act)
            {
                case "list":
                {
                    var scales = new List<object>();
                    string curName = doc.Database.Cannoscale?.Name;
                    foreach (ObjectContext ctx in occ)
                    {
                        if (ctx is AnnotationScale sc)
                        {
                            scales.Add(new Dictionary<string, object>
                            {
                                ["name"] = sc.Name,
                                ["paper_units"] = sc.PaperUnits,
                                ["drawing_units"] = sc.DrawingUnits,
                                ["scale"] = sc.DrawingUnits != 0 ? Math.Round(sc.PaperUnits / sc.DrawingUnits, 6) : 1.0,
                                ["current"] = string.Equals(sc.Name, curName, StringComparison.OrdinalIgnoreCase),
                            });
                        }
                    }
                    return new Dictionary<string, object> { ["current_scale"] = curName, ["count"] = scales.Count, ["scales"] = scales };
                }
                case "set_current":
                {
                    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");
                    if (!occ.HasContext(name)) throw new InvalidOperationException($"Escala '{name}' nao encontrada.");
                    var sc = (AnnotationScale)occ.GetContext(name);
                    doc.Database.Cannoscale = sc;
                    return new Dictionary<string, object> { ["current_scale"] = sc.Name };
                }
                case "add":
                {
                    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");
                    if (occ.HasContext(name)) throw new InvalidOperationException($"Escala '{name}' ja existe.");
                    var sc = new AnnotationScale
                    {
                        Name = name,
                        PaperUnits = paperUnits > 0 ? paperUnits : 1.0,
                        DrawingUnits = drawingUnits > 0 ? drawingUnits : 1.0,
                    };
                    occ.AddContext(sc);
                    return new Dictionary<string, object> { ["added"] = sc.Name, ["paper_units"] = sc.PaperUnits, ["drawing_units"] = sc.DrawingUnits };
                }
                default:
                    throw new ArgumentException($"Acao desconhecida em manage_scales: {action}");
            }
        }

        private static object HandleDrawRectangle(Point3d? p1, Point3d? p2, Point3d? center, double? width, double? height, double rotationDeg, double filletRadius, string layer, int? color)
        {
            double cx, cy, w, h;
            if (p1.HasValue && p2.HasValue)
            {
                w = Math.Abs(p2.Value.X - p1.Value.X);
                h = Math.Abs(p2.Value.Y - p1.Value.Y);
                cx = (p1.Value.X + p2.Value.X) * 0.5;
                cy = (p1.Value.Y + p2.Value.Y) * 0.5;
            }
            else if (width.HasValue && height.HasValue)
            {
                var c = center ?? Point3d.Origin;
                cx = c.X;
                cy = c.Y;
                w = Math.Abs(width.Value);
                h = Math.Abs(height.Value);
            }
            else
            {
                throw new ArgumentException("Informe (p1 e p2) ou (width e height).");
            }

            if (w <= 0 || h <= 0) throw new ArgumentException("Largura e altura devem ser maiores que zero.");

            var doc = RequireDoc();
            var pl = new Polyline();
            double hw = w * 0.5, hh = h * 0.5;
            double r = Math.Max(0.0, Math.Min(filletRadius, Math.Min(hw, hh) * 0.999));

            if (r > 1e-6)
            {
                double b = Math.Tan(Math.PI / 8.0);
                var pts = new (double x, double y, double bulge)[]
                {
                    (-hw + r, -hh, 0),
                    ( hw - r, -hh, b),
                    ( hw, -hh + r, 0),
                    ( hw,  hh - r, b),
                    ( hw - r,  hh, 0),
                    (-hw + r,  hh, b),
                    (-hw,  hh - r, 0),
                    (-hw, -hh + r, b),
                };
                for (int i = 0; i < pts.Length; i++)
                    pl.AddVertexAt(i, new Point2d(cx + pts[i].x, cy + pts[i].y), pts[i].bulge, 0, 0);
            }
            else
            {
                pl.AddVertexAt(0, new Point2d(cx - hw, cy - hh), 0, 0, 0);
                pl.AddVertexAt(1, new Point2d(cx + hw, cy - hh), 0, 0, 0);
                pl.AddVertexAt(2, new Point2d(cx + hw, cy + hh), 0, 0, 0);
                pl.AddVertexAt(3, new Point2d(cx - hw, cy + hh), 0, 0, 0);
            }
            pl.Closed = true;

            if (Math.Abs(rotationDeg) > 1e-9)
                pl.TransformBy(Matrix3d.Rotation(rotationDeg * Math.PI / 180.0, Vector3d.ZAxis, new Point3d(cx, cy, 0)));
            if (color.HasValue)
                pl.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)color.Value);

            var res = AppendNewEntity(doc, pl, layer, out _);
            NotifyAction(doc, $"+Retangulo ({w:0.##}x{h:0.##})");
            return res;
        }

        private static object HandleDrawPolygon(Point3d center, int sides, double radius, bool inscribed, double rotationDeg, string layer, int? color)
        {
            if (sides < 3) throw new ArgumentException("Poligono precisa de pelo menos 3 lados.");
            if (radius <= 0) throw new ArgumentException("Raio deve ser maior que zero.");

            var doc = RequireDoc();
            double effR = inscribed ? radius : radius / Math.Cos(Math.PI / sides);
            double rotRad = rotationDeg * Math.PI / 180.0;
            var pl = new Polyline();
            for (int i = 0; i < sides; i++)
            {
                double ang = rotRad + 2.0 * Math.PI * i / sides;
                pl.AddVertexAt(i, new Point2d(center.X + effR * Math.Cos(ang), center.Y + effR * Math.Sin(ang)), 0, 0, 0);
            }
            pl.Closed = true;
            if (color.HasValue)
                pl.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)color.Value);

            var res = AppendNewEntity(doc, pl, layer, out _);
            NotifyAction(doc, $"+Poligono ({sides} lados, R={radius:0.##})");
            return res;
        }

        private static object HandleDivideEntity(string handle, int? segments, double? spacing, string blockName, bool createPoints, string layer)
        {
            var doc = RequireDoc();
            var pts = new List<double[]>();
            var createdHandles = new List<string>();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var id = ResolveHandle(doc.Database, handle);
                var ent = tr.GetObject(id, OpenMode.ForRead);
                if (ent is not Curve curve)
                    throw new InvalidOperationException($"Entidade '{ent.GetType().Name}' nao e uma curva.");

                double totalLen = curve.GetDistanceAtParameter(curve.EndParam) - curve.GetDistanceAtParameter(curve.StartParam);
                var dists = new List<double>();
                if (segments.HasValue && segments.Value > 1)
                {
                    double step = totalLen / segments.Value;
                    for (int i = 1; i < segments.Value; i++)
                        dists.Add(i * step);
                }
                else if (spacing.HasValue && spacing.Value > 0)
                {
                    for (double d = spacing.Value; d < totalLen - 1e-6; d += spacing.Value)
                        dists.Add(d);
                }
                else
                {
                    throw new ArgumentException("Informe 'segments' (> 1) ou 'spacing' (> 0).");
                }

                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                bool useBlock = !string.IsNullOrWhiteSpace(blockName) && bt.Has(blockName);
                ObjectId blkId = useBlock ? bt[blockName] : ObjectId.Null;

                foreach (double d in dists)
                {
                    var pt = curve.GetPointAtDist(d);
                    pts.Add(new[] { pt.X, pt.Y, pt.Z });
                    if (useBlock)
                    {
                        var br = new BlockReference(pt, blkId);
                        EnsureLayerAndApply(tr, doc.Database, br, layer);
                        ms.AppendEntity(br);
                        tr.AddNewlyCreatedDBObject(br, true);
                        createdHandles.Add(br.Handle.ToString());
                    }
                    else if (createPoints)
                    {
                        var dp = new DBPoint(pt);
                        EnsureLayerAndApply(tr, doc.Database, dp, layer);
                        ms.AppendEntity(dp);
                        tr.AddNewlyCreatedDBObject(dp, true);
                        createdHandles.Add(dp.Handle.ToString());
                    }
                }
                tr.Commit();
            }
            doc.Editor.UpdateScreen();
            NotifyAction(doc, $"Divisao em {pts.Count} ponto(s)");
            return new Dictionary<string, object> { ["count"] = pts.Count, ["points"] = pts, ["created_handles"] = createdHandles };
        }

        private static object HandleCreateBlock(string name, List<string> handles, Point3d basePoint, bool replaceWithInsert, string description)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");
            if (handles.Count == 0) throw new ArgumentException("Parametro 'handles' obrigatorio.");
            var doc = RequireDoc();
            Dictionary<string, object> insertRes = null;
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForWrite);
                if (bt.Has(name)) throw new InvalidOperationException($"Bloco '{name}' ja existe.");

                var btr = new BlockTableRecord
                {
                    Name = name,
                    Origin = Point3d.Origin,
                    Comments = description ?? "",
                };
                var btrId = bt.Add(btr);
                tr.AddNewlyCreatedDBObject(btr, true);

                var disp = Matrix3d.Displacement(Point3d.Origin - basePoint);
                var origIds = new List<ObjectId>();
                foreach (var h in handles)
                {
                    var id = ResolveHandle(doc.Database, h);
                    origIds.Add(id);
                    var ent = (Entity)tr.GetObject(id, OpenMode.ForRead);
                    var clone = (Entity)ent.Clone();
                    clone.TransformBy(disp);
                    btr.AppendEntity(clone);
                    tr.AddNewlyCreatedDBObject(clone, true);
                }

                if (replaceWithInsert)
                {
                    foreach (var id in origIds)
                    {
                        var ent = tr.GetObject(id, OpenMode.ForWrite);
                        if (!ent.IsErased) ent.Erase();
                    }
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                    var br = new BlockReference(basePoint, btrId);
                    ms.AppendEntity(br);
                    tr.AddNewlyCreatedDBObject(br, true);
                    insertRes = SummarizeEntity(br);
                }
                tr.Commit();
            }
            doc.Editor.UpdateScreen();
            NotifyAction(doc, $"+Bloco '{name}' ({handles.Count} entidades)");
            return new Dictionary<string, object>
            {
                ["name"] = name,
                ["entities_count"] = handles.Count,
                ["replaced_with_insert"] = replaceWithInsert,
                ["insert"] = insertRes,
            };
        }

        private static Dictionary<string, object> SummarizeDimStyle(DimStyleTableRecord d, ObjectId currentId)
        {
            return new Dictionary<string, object>
            {
                ["name"] = d.Name,
                ["current"] = d.ObjectId == currentId,
                ["text_height"] = Math.Round(d.Dimtxt, 6),
                ["arrow_size"] = Math.Round(d.Dimasz, 6),
                ["dim_scale"] = Math.Round(d.Dimscale, 6),
                ["precision"] = d.Dimdec,
                ["text_color"] = d.Dimclrt.ColorIndex,
                ["line_color"] = d.Dimclrd.ColorIndex,
                ["ext_offset"] = Math.Round(d.Dimexo, 6),
                ["ext_extend"] = Math.Round(d.Dimexe, 6),
            };
        }

        private static object HandleManageDimStyle(string action, string name, double? textHeight, double? arrowSize, double? dimScale, int? precision, int? textColor, int? lineColor, double? extOffset, double? extExtend)
        {
            var doc = RequireDoc();
            string act = (action ?? "list").Trim().ToLowerInvariant();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var dst = (DimStyleTable)tr.GetObject(doc.Database.DimStyleTableId, OpenMode.ForRead);
                if (act == "list")
                {
                    var list = new List<object>();
                    foreach (ObjectId id in dst)
                    {
                        var d = (DimStyleTableRecord)tr.GetObject(id, OpenMode.ForRead);
                        list.Add(SummarizeDimStyle(d, doc.Database.Dimstyle));
                    }
                    tr.Commit();
                    return new Dictionary<string, object> { ["count"] = list.Count, ["dimstyles"] = list };
                }

                if (act == "get")
                {
                    var targetId = !string.IsNullOrWhiteSpace(name) && dst.Has(name) ? dst[name] : doc.Database.Dimstyle;
                    var d = (DimStyleTableRecord)tr.GetObject(targetId, OpenMode.ForRead);
                    var res = SummarizeDimStyle(d, doc.Database.Dimstyle);
                    tr.Commit();
                    return res;
                }

                if (act == "set_current")
                {
                    if (string.IsNullOrWhiteSpace(name) || !dst.Has(name))
                        throw new InvalidOperationException($"DimStyle '{name}' nao encontrado.");
                    var d = (DimStyleTableRecord)tr.GetObject(dst[name], OpenMode.ForRead);
                    doc.Database.Dimstyle = dst[name];
                    doc.Database.SetDimstyleData(d);
                    var res = SummarizeDimStyle(d, doc.Database.Dimstyle);
                    tr.Commit();
                    return res;
                }

                if (act == "create" || act == "configure")
                {
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        if (act == "configure") name = ((DimStyleTableRecord)tr.GetObject(doc.Database.Dimstyle, OpenMode.ForRead)).Name;
                        else throw new ArgumentException("Parametro 'name' obrigatorio.");
                    }
                    DimStyleTableRecord d;
                    if (dst.Has(name))
                    {
                        d = (DimStyleTableRecord)tr.GetObject(dst[name], OpenMode.ForWrite);
                    }
                    else
                    {
                        dst.UpgradeOpen();
                        d = new DimStyleTableRecord { Name = name };
                        dst.Add(d);
                        tr.AddNewlyCreatedDBObject(d, true);
                    }
                    if (textHeight.HasValue) d.Dimtxt = textHeight.Value;
                    if (arrowSize.HasValue) d.Dimasz = arrowSize.Value;
                    if (dimScale.HasValue) d.Dimscale = dimScale.Value;
                    if (precision.HasValue) d.Dimdec = precision.Value;
                    if (textColor.HasValue) d.Dimclrt = Color.FromColorIndex(ColorMethod.ByAci, (short)textColor.Value);
                    if (lineColor.HasValue)
                    {
                        var lc = Color.FromColorIndex(ColorMethod.ByAci, (short)lineColor.Value);
                        d.Dimclrd = lc;
                        d.Dimclre = lc;
                    }
                    if (extOffset.HasValue) d.Dimexo = extOffset.Value;
                    if (extExtend.HasValue) d.Dimexe = extExtend.Value;

                    if (d.ObjectId == doc.Database.Dimstyle)
                        doc.Database.SetDimstyleData(d);

                    var res = SummarizeDimStyle(d, doc.Database.Dimstyle);
                    tr.Commit();
                    return res;
                }

                throw new ArgumentException($"Acao desconhecida em manage_dimstyle: {action}");
            }
        }

        private static object HandleManageLinetype(string action, string name, string file, List<double> pattern, string description)
        {
            var doc = RequireDoc();
            string act = (action ?? "list").Trim().ToLowerInvariant();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var ltt = (LinetypeTable)tr.GetObject(doc.Database.LinetypeTableId, OpenMode.ForRead);
                if (act == "list")
                {
                    var list = new List<object>();
                    foreach (ObjectId id in ltt)
                    {
                        var lt = (LinetypeTableRecord)tr.GetObject(id, OpenMode.ForRead);
                        list.Add(new Dictionary<string, object>
                        {
                            ["name"] = lt.Name,
                            ["description"] = lt.Comments,
                            ["pattern_length"] = Math.Round(lt.PatternLength, 4),
                            ["current"] = id == doc.Database.Celtype,
                        });
                    }
                    tr.Commit();
                    return new Dictionary<string, object> { ["count"] = list.Count, ["linetypes"] = list };
                }

                if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");

                if (act == "load")
                {
                    if (!ltt.Has(name))
                    {
                        string[] candidates = !string.IsNullOrWhiteSpace(file)
                            ? new[] { file }
                            : new[] { "zwcadiso.lin", "zwcad.lin", "acadiso.lin", "acad.lin" };
                        bool loaded = false;
                        foreach (var f in candidates)
                        {
                            try { doc.Database.LoadLineTypeFile(name, f); loaded = true; break; }
                            catch { }
                        }
                        if (!loaded && !ltt.Has(name))
                            throw new InvalidOperationException($"Nao foi possivel carregar o linetype '{name}'.");
                    }
                    tr.Commit();
                    return new Dictionary<string, object> { ["loaded"] = name };
                }

                if (act == "create")
                {
                    if (ltt.Has(name)) throw new InvalidOperationException($"Linetype '{name}' ja existe.");
                    if (pattern == null || pattern.Count == 0) throw new ArgumentException("Parametro 'pattern' obrigatorio.");
                    ltt.UpgradeOpen();
                    double total = 0;
                    foreach (var d in pattern) total += Math.Abs(d);
                    var rec = new LinetypeTableRecord
                    {
                        Name = name,
                        Comments = description ?? "",
                        NumDashes = pattern.Count,
                        PatternLength = total,
                    };
                    for (int i = 0; i < pattern.Count; i++)
                        rec.SetDashLengthAt(i, pattern[i]);
                    ltt.Add(rec);
                    tr.AddNewlyCreatedDBObject(rec, true);
                    tr.Commit();
                    return new Dictionary<string, object> { ["created"] = name, ["pattern_length"] = total };
                }

                if (act == "set_current")
                {
                    if (!ltt.Has(name)) throw new InvalidOperationException($"Linetype '{name}' nao encontrado.");
                    doc.Database.Celtype = ltt[name];
                    tr.Commit();
                    return new Dictionary<string, object> { ["current_linetype"] = name };
                }

                throw new ArgumentException($"Acao desconhecida em manage_linetype: {action}");
            }
        }

        private static object HandleArrayEntities(List<string> handles, string arrayType, int rows, int cols, double rowSpacing, double colSpacing, Point3d center, int count, double angleDeg, bool rotateItems)
        {
            if (handles.Count == 0) throw new ArgumentException("Parametro 'handles' obrigatorio.");
            var doc = RequireDoc();
            var created = new List<object>();
            string kind = (arrayType ?? "rectangular").Trim().ToLowerInvariant();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var srcEnts = new List<Entity>();
                foreach (var h in handles)
                    srcEnts.Add((Entity)tr.GetObject(ResolveHandle(doc.Database, h), OpenMode.ForRead));

                if (kind == "polar")
                {
                    int n = Math.Max(2, count);
                    double totalRad = angleDeg * Math.PI / 180.0;
                    double step = Math.Abs(angleDeg) >= 359.999 ? totalRad / n : totalRad / (n - 1);
                    for (int i = 1; i < n; i++)
                    {
                        double ang = i * step;
                        foreach (var src in srcEnts)
                        {
                            var clone = (Entity)src.Clone();
                            if (rotateItems)
                            {
                                clone.TransformBy(Matrix3d.Rotation(ang, Vector3d.ZAxis, center));
                            }
                            else
                            {
                                Point3d refPt = center;
                                try
                                {
                                    var ext = src.GeometricExtents;
                                    refPt = new Point3d(
                                        (ext.MinPoint.X + ext.MaxPoint.X) * 0.5,
                                        (ext.MinPoint.Y + ext.MaxPoint.Y) * 0.5,
                                        (ext.MinPoint.Z + ext.MaxPoint.Z) * 0.5);
                                }
                                catch { }
                                var rotatedRef = refPt.TransformBy(Matrix3d.Rotation(ang, Vector3d.ZAxis, center));
                                clone.TransformBy(Matrix3d.Displacement(rotatedRef - refPt));
                            }
                            ms.AppendEntity(clone);
                            tr.AddNewlyCreatedDBObject(clone, true);
                            created.Add(SummarizeEntity(clone));
                        }
                    }
                }
                else
                {
                    int rCount = Math.Max(1, rows);
                    int cCount = Math.Max(1, cols);
                    for (int r = 0; r < rCount; r++)
                    {
                        for (int c = 0; c < cCount; c++)
                        {
                            if (r == 0 && c == 0) continue;
                            var mat = Matrix3d.Displacement(new Vector3d(c * colSpacing, r * rowSpacing, 0));
                            foreach (var src in srcEnts)
                            {
                                var clone = (Entity)src.Clone();
                                clone.TransformBy(mat);
                                ms.AppendEntity(clone);
                                tr.AddNewlyCreatedDBObject(clone, true);
                                created.Add(SummarizeEntity(clone));
                            }
                        }
                    }
                }
                tr.Commit();
            }
            doc.Editor.UpdateScreen();
            NotifyAction(doc, $"+Array ({kind}): {created.Count} copia(s)");
            return new Dictionary<string, object> { ["array_type"] = kind, ["created_count"] = created.Count, ["created"] = created };
        }

        private static object HandleManageTextStyle(string action, string name, string fontFile, double? height, double? widthFactor, double? obliqueDeg)
        {
            var doc = RequireDoc();
            string act = (action ?? "list").Trim().ToLowerInvariant();
            using (doc.LockDocument())
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var tst = (TextStyleTable)tr.GetObject(doc.Database.TextStyleTableId, OpenMode.ForRead);
                if (act == "list")
                {
                    var list = new List<object>();
                    foreach (ObjectId id in tst)
                    {
                        var ts = (TextStyleTableRecord)tr.GetObject(id, OpenMode.ForRead);
                        list.Add(new Dictionary<string, object>
                        {
                            ["name"] = ts.Name,
                            ["font_file"] = ts.FileName,
                            ["height"] = Math.Round(ts.TextSize, 6),
                            ["width_factor"] = Math.Round(ts.XScale, 4),
                            ["oblique_deg"] = Math.Round(ts.ObliquingAngle * 180.0 / Math.PI, 2),
                            ["current"] = id == doc.Database.Textstyle,
                        });
                    }
                    tr.Commit();
                    return new Dictionary<string, object> { ["count"] = list.Count, ["textstyles"] = list };
                }

                if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");

                if (act == "create")
                {
                    TextStyleTableRecord ts;
                    if (tst.Has(name))
                    {
                        ts = (TextStyleTableRecord)tr.GetObject(tst[name], OpenMode.ForWrite);
                    }
                    else
                    {
                        tst.UpgradeOpen();
                        ts = new TextStyleTableRecord { Name = name };
                        tst.Add(ts);
                        tr.AddNewlyCreatedDBObject(ts, true);
                    }
                    if (!string.IsNullOrWhiteSpace(fontFile)) ts.FileName = fontFile;
                    if (height.HasValue) ts.TextSize = height.Value;
                    if (widthFactor.HasValue) ts.XScale = widthFactor.Value;
                    if (obliqueDeg.HasValue) ts.ObliquingAngle = obliqueDeg.Value * Math.PI / 180.0;
                    tr.Commit();
                    return new Dictionary<string, object> { ["name"] = ts.Name, ["font_file"] = ts.FileName };
                }

                if (act == "set_current")
                {
                    if (!tst.Has(name)) throw new InvalidOperationException($"TextStyle '{name}' nao encontrado.");
                    doc.Database.Textstyle = tst[name];
                    tr.Commit();
                    return new Dictionary<string, object> { ["current_textstyle"] = name };
                }

                throw new ArgumentException($"Acao desconhecida em manage_textstyle: {action}");
            }
        }

        private static object HandleManageLayouts(string action, string name, string newName)
        {
            var doc = RequireDoc();
            var lm = LayoutManager.Current;
            string act = (action ?? "list").Trim().ToLowerInvariant();
            switch (act)
            {
                case "list":
                {
                    var layouts = new List<object>();
                    string cur = lm.CurrentLayout;
                    using (doc.LockDocument())
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        var layoutDict = (DBDictionary)tr.GetObject(doc.Database.LayoutDictionaryId, OpenMode.ForRead);
                        foreach (DBDictionaryEntry entry in layoutDict)
                        {
                            var lyt = (Layout)tr.GetObject(entry.Value, OpenMode.ForRead);
                            layouts.Add(new Dictionary<string, object>
                            {
                                ["name"] = lyt.LayoutName,
                                ["tab_order"] = lyt.TabOrder,
                                ["is_model"] = lyt.ModelType,
                                ["current"] = string.Equals(lyt.LayoutName, cur, StringComparison.OrdinalIgnoreCase),
                            });
                        }
                        tr.Commit();
                    }
                    return new Dictionary<string, object> { ["current_layout"] = cur, ["count"] = layouts.Count, ["layouts"] = layouts };
                }
                case "create":
                {
                    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");
                    lm.CreateLayout(name);
                    return new Dictionary<string, object> { ["created"] = name };
                }
                case "switch":
                {
                    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");
                    lm.CurrentLayout = name;
                    return new Dictionary<string, object> { ["current_layout"] = lm.CurrentLayout };
                }
                case "delete":
                {
                    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Parametro 'name' obrigatorio.");
                    lm.DeleteLayout(name);
                    return new Dictionary<string, object> { ["deleted"] = name };
                }
                case "rename":
                {
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(newName))
                        throw new ArgumentException("Parametros 'name' e 'new_name' obrigatorios.");
                    lm.RenameLayout(name, newName);
                    return new Dictionary<string, object> { ["old_name"] = name, ["new_name"] = newName };
                }
                default:
                    throw new ArgumentException($"Acao desconhecida em manage_layouts: {action}");
            }
        }

        private static string GetZwcadRoamableRoot()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\ZWSOFT\ZWCAD\2025\en-US\Profiles\Default");
                var val = key?.GetValue("RoamableRootFolder")?.ToString();
                if (!string.IsNullOrWhiteSpace(val) && Directory.Exists(val))
                    return val;
            }
            catch { }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ZWSOFT", "ZWCAD", "2025", "en-US");
        }

        private static Dictionary<string, object> InspectLispFile(string filePath, string sourceTag)
        {
            var commands = new List<object>();
            var functions = new List<string>();
            bool exists = File.Exists(filePath);
            if (exists && filePath.EndsWith(".lsp", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var lines = File.ReadAllLines(filePath);
                    var rx = new Regex(@"^\s*\(\s*defun\s+(c:)?([^\s();""]+)", RegexOptions.IgnoreCase);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        var m = rx.Match(lines[i]);
                        if (!m.Success) continue;
                        bool isCmd = !string.IsNullOrEmpty(m.Groups[1].Value);
                        string name = m.Groups[2].Value;
                        if (isCmd)
                        {
                            var descLines = new List<string>();
                            for (int j = Math.Max(0, i - 3); j < i; j++)
                            {
                                var t = lines[j].Trim();
                                if (t.StartsWith(";"))
                                    descLines.Add(t.TrimStart(';', ' ', '\t'));
                            }
                            commands.Add(new Dictionary<string, object>
                            {
                                ["command"] = name,
                                ["lisp_call"] = $"(c:{name})",
                                ["description"] = string.Join(" ", descLines),
                            });
                        }
                        else if (!name.StartsWith("_"))
                        {
                            functions.Add(name);
                        }
                    }
                }
                catch { }
            }
            return new Dictionary<string, object>
            {
                ["path"] = filePath,
                ["name"] = Path.GetFileName(filePath),
                ["exists"] = exists,
                ["source"] = sourceTag,
                ["commands"] = commands,
                ["functions"] = functions,
            };
        }

        private static object HandleListLisps(bool includeSupportPaths)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new List<object>();

            void AddFile(string rawPath, string sourceTag)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) return;
                string norm = rawPath.Trim().Replace('/', Path.DirectorySeparatorChar);
                if (!seen.Add(norm)) return;
                files.Add(InspectLispFile(norm, sourceTag));
            }

            string roamable = GetZwcadRoamableRoot();
            string startupFile = Path.Combine(roamable, "AppAutoLoad.app");
            if (File.Exists(startupFile))
            {
                foreach (var line in File.ReadAllLines(startupFile))
                    AddFile(line, "startup_suite");
            }

            string apploadFile = Path.Combine(roamable, "appload.dfs");
            if (File.Exists(apploadFile))
            {
                foreach (var line in File.ReadAllLines(apploadFile))
                    AddFile(line, "appload_history");
            }

            if (includeSupportPaths)
            {
                try
                {
                    var srch = ZwApp.GetSystemVariable("SRCHPATH")?.ToString() ?? "";
                    foreach (var dir in srch.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var trimmed = dir.Trim();
                        if (!Directory.Exists(trimmed)) continue;
                        if (trimmed.IndexOf(@"Program Files\ZWSOFT", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        foreach (var f in Directory.GetFiles(trimmed, "*.lsp"))
                            AddFile(f, "support_path");
                        foreach (var f in Directory.GetFiles(trimmed, "*.fas"))
                            AddFile(f, "support_path");
                        foreach (var f in Directory.GetFiles(trimmed, "*.vlx"))
                            AddFile(f, "support_path");
                    }
                }
                catch { }
            }

            return new Dictionary<string, object>
            {
                ["count"] = files.Count,
                ["startup_suite_file"] = startupFile,
                ["lisps"] = files,
            };
        }

        private static object HandleLoadLisp(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException($"Arquivo LISP nao encontrado: {path}");
            var doc = RequireDoc();
            string escaped = path.Replace("\\", "/").Replace("\"", "\\\"");
            doc.SendStringToExecute($"(load \"{escaped}\") ", true, false, false);
            NotifyAction(doc, $"LISP carregada: {Path.GetFileName(path)}");
            return new Dictionary<string, object> { ["loaded"] = path };
        }

        private static async Task<object> HandleRunLispAsync(Dictionary<string, object> req)
        {
            string expr = GetStr(req, "expression").Trim();
            if (string.IsNullOrWhiteSpace(expr))
                throw new ArgumentException("Parametro 'expression' obrigatorio.");
            var inputs = GetStringList(req, "inputs");
            double timeoutSec = GetDouble(req, "timeout_sec", 10.0);

            string resFile = Path.Combine(Path.GetTempPath(), $"zwcad_lisp_{Guid.NewGuid():N}.txt");
            string escapedResFile = resFile.Replace("\\", "/");

            await RunOnUiThreadAsync(() =>
            {
                var doc = RequireDoc();
                string lispExpr = expr.StartsWith("(") ? expr : $"(command \"_.{expr}\")";
                string wrapped =
                    $"(progn " +
                    $"(setq _zw_r (vl-catch-all-apply (function (lambda () {lispExpr})))) " +
                    $"(setq _zw_f (open \"{escapedResFile}\" \"w\")) " +
                    $"(if _zw_f (progn " +
                    $"(if (vl-catch-all-error-p _zw_r) " +
                    $"(write-line (strcat \"ERR:\" (vl-catch-all-error-message _zw_r)) _zw_f) " +
                    $"(write-line (strcat \"OK:\" (vl-prin1-to-string _zw_r)) _zw_f)) " +
                    $"(close _zw_f))) " +
                    $"(princ))";
                var sb = new StringBuilder();
                sb.Append(wrapped).Append('\n');
                foreach (var inp in inputs)
                    sb.Append(inp).Append('\n');
                doc.SendStringToExecute(sb.ToString(), true, false, false);
                NotifyAction(doc, $"Executando LISP: {expr}");
                return true;
            }).ConfigureAwait(false);

            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(Math.Max(1.0, timeoutSec));
                while (DateTime.UtcNow < deadline)
                {
                    if (File.Exists(resFile))
                    {
                        await Task.Delay(50).ConfigureAwait(false);
                        try
                        {
                            string content = File.ReadAllText(resFile, Encoding.UTF8).Trim();
                            if (content.StartsWith("ERR:"))
                            {
                                return new Dictionary<string, object>
                                {
                                    ["ok"] = false,
                                    ["expression"] = expr,
                                    ["error"] = content.Substring(4),
                                };
                            }
                            return new Dictionary<string, object>
                            {
                                ["ok"] = true,
                                ["expression"] = expr,
                                ["result"] = content.StartsWith("OK:") ? content.Substring(3) : content,
                            };
                        }
                        catch { }
                    }
                    await Task.Delay(80).ConfigureAwait(false);
                }

                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["expression"] = expr,
                    ["timeout"] = true,
                    ["note"] = "Expressao enviada ao ZWCAD, mas o retorno nao foi gravado dentro do tempo limite (pode estar aguardando interacao na tela).",
                };
            }
            finally
            {
                try { if (File.Exists(resFile)) File.Delete(resFile); } catch { }
            }
        }

        private static string GetStr(Dictionary<string, object> req, string key, string def = "")
        {
            return req.TryGetValue(key, out var v) && v != null ? v.ToString() : def;
        }

        private static bool GetBool(Dictionary<string, object> req, string key, bool def = false)
        {
            return req.TryGetValue(key, out var v) && v != null ? Convert.ToBoolean(v, CultureInfo.InvariantCulture) : def;
        }

        private static bool? GetBoolNullable(Dictionary<string, object> req, string key)
        {
            return req.TryGetValue(key, out var v) && v != null ? Convert.ToBoolean(v, CultureInfo.InvariantCulture) : (bool?)null;
        }

        private static int GetInt(Dictionary<string, object> req, string key, int def = 0)
        {
            return req.TryGetValue(key, out var v) && v != null ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : def;
        }

        private static int? GetIntNullable(Dictionary<string, object> req, string key)
        {
            return req.TryGetValue(key, out var v) && v != null ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : (int?)null;
        }

        private static double GetDouble(Dictionary<string, object> req, string key, double def = 0.0)
        {
            return req.TryGetValue(key, out var v) && v != null ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : def;
        }

        private static double? GetDoubleNullable(Dictionary<string, object> req, string key)
        {
            return req.TryGetValue(key, out var v) && v != null ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : (double?)null;
        }

        private static Point3d GetPoint3d(Dictionary<string, object> req, string key)
        {
            var arr = (System.Collections.IEnumerable)req[key];
            var vals = new List<double>();
            foreach (var x in arr) vals.Add(Convert.ToDouble(x, CultureInfo.InvariantCulture));
            return new Point3d(vals[0], vals[1], vals.Count > 2 ? vals[2] : 0.0);
        }

        private static Point3d? GetPoint3dNullable(Dictionary<string, object> req, string key)
        {
            if (!req.TryGetValue(key, out var v) || v == null) return null;
            return GetPoint3d(req, key);
        }

        private static Vector3d GetVector3d(Dictionary<string, object> req, string key)
        {
            var p = GetPoint3d(req, key);
            return new Vector3d(p.X, p.Y, p.Z);
        }

        private static List<Point3d> GetPoint3dList(Dictionary<string, object> req, string key)
        {
            var pts = new List<Point3d>();
            var outer = (System.Collections.IEnumerable)req[key];
            foreach (var item in outer)
            {
                var inner = (System.Collections.IEnumerable)item;
                var vals = new List<double>();
                foreach (var x in inner) vals.Add(Convert.ToDouble(x, CultureInfo.InvariantCulture));
                pts.Add(new Point3d(vals[0], vals[1], vals.Count > 2 ? vals[2] : 0.0));
            }
            return pts;
        }

        private static List<Point2d> GetPoints2d(Dictionary<string, object> req, string key)
        {
            var pts = new List<Point2d>();
            var outer = (System.Collections.IEnumerable)req[key];
            foreach (var item in outer)
            {
                var inner = (System.Collections.IEnumerable)item;
                var vals = new List<double>();
                foreach (var x in inner) vals.Add(Convert.ToDouble(x, CultureInfo.InvariantCulture));
                pts.Add(new Point2d(vals[0], vals[1]));
            }
            return pts;
        }

        private static List<double> GetDoubleList(Dictionary<string, object> req, string key)
        {
            if (!req.TryGetValue(key, out var v) || v == null) return null;
            var list = new List<double>();
            foreach (var x in (System.Collections.IEnumerable)v) list.Add(Convert.ToDouble(x, CultureInfo.InvariantCulture));
            return list;
        }

        private static List<string> GetStringList(Dictionary<string, object> req, string key)
        {
            var list = new List<string>();
            if (!req.TryGetValue(key, out var v) || v == null) return list;
            foreach (var x in (System.Collections.IEnumerable)v) list.Add(x?.ToString() ?? "");
            return list;
        }
    }
}
