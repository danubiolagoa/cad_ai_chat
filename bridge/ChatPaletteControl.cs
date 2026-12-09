using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.Windows;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;

namespace ZwcadMcpBridge
{
    internal sealed class ProviderItem
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public bool Available { get; set; }
        public List<string> Models { get; set; } = new List<string>();
        public string DefaultModel { get; set; } = "";

        public override string ToString() => Available ? Name : $"{Name} (indisponivel)";
    }

    public class ChatPanelControl : UserControl
    {
        private const string BaseBackendUrl = "http://127.0.0.1:18434";
        private const string ChatStreamUrl = BaseBackendUrl + "/chat/stream";
        private const string ChatUrl = BaseBackendUrl + "/chat";
        private const string CancelUrl = BaseBackendUrl + "/cancel";
        private const string ProvidersUrl = BaseBackendUrl + "/providers";
        private const string HistoryUrl = BaseBackendUrl + "/history";
        private const string ClearUrl = BaseBackendUrl + "/clear";
        private const string HealthUrl = BaseBackendUrl + "/health";
        private const string AutoModelLabel = "Auto (padrao)";

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private static readonly SemaphoreSlim BackendStartLock = new SemaphoreSlim(1, 1);

        private readonly ComboBox _cmbProvider;
        private readonly ComboBox _cmbModel;
        private readonly CheckBox _chkFollow;
        private readonly CheckBox _chkThinking;
        private readonly RichTextBox _rtbHistory;
        private readonly TextBox _txtInput;
        private readonly Button _btnSend;
        private readonly Button _btnClear;
        private readonly Label _lblConnDot;
        private readonly Label _lblStatus;
        private readonly System.Windows.Forms.Timer _healthTimer;

        private readonly Font _fontRegular;
        private readonly Font _fontBold;
        private readonly Font _fontItalic;
        private readonly Font _fontSmall;

        private readonly List<ProviderItem> _providers = new List<ProviderItem>();
        private bool _providersLoadedFromBackend;
        private string _loadedDocKey;
        private string _savedProvider;
        private string _savedModel;
        private bool _suppressProviderChanged;
        private bool _isBusy;
        private volatile HttpWebRequest _activeRequest;
        private volatile CancellationTokenSource _chatCts;
        private CancellationTokenSource _historyCts;

        private static (string pythonExe, string backendScript, string rootDir) ResolveBackendPaths()
        {
            string dir = Path.GetDirectoryName(typeof(ChatPanelControl).Assembly.Location) ?? "";
            string root = null;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "chat_backend.py")))
                {
                    root = dir;
                    break;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            if (root == null)
                throw new FileNotFoundException("Backend chat_backend.py nao encontrado.");

            string backend = Path.Combine(root, "chat_backend.py");
            string venvPython = Path.Combine(root, ".venv", "Scripts", "python.exe");
            string python = File.Exists(venvPython) ? venvPython : "python";
            return (python, backend, root);
        }

        public ChatPanelControl()
        {
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Color.FromArgb(30, 30, 34);
            ForeColor = Color.Gainsboro;
            Dock = DockStyle.Fill;
            Font = new Font("Segoe UI", 9.5f);

            _fontRegular = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            _fontBold = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _fontItalic = new Font("Segoe UI", 9.0f, FontStyle.Italic);
            _fontSmall = new Font("Segoe UI", 8.2f, FontStyle.Regular);

            // Top bar with TableLayoutPanel (no hardcoded overlapping coordinates)
            var topBar = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 3,
                RowCount = 3,
                Padding = new Padding(8, 6, 8, 6),
                BackColor = Color.FromArgb(40, 40, 46),
            };
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var lblAgent = new Label
            {
                Text = "Agente:",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                ForeColor = Color.Silver,
                Margin = new Padding(0, 5, 6, 3),
            };
            _cmbProvider = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(52, 52, 60),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Margin = new Padding(0, 2, 6, 3),
            };

            _btnClear = new Button
            {
                Text = "Limpar",
                AutoSize = true,
                MinimumSize = new Size(64, 26),
                Anchor = AnchorStyles.Right,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(60, 60, 68),
                ForeColor = Color.White,
                Margin = new Padding(0, 2, 0, 3),
            };
            _btnClear.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 90);
            _btnClear.Click += async (_, _) => await ClearHistoryAsync();

            var lblModel = new Label
            {
                Text = "Modelo:",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                ForeColor = Color.Silver,
                Margin = new Padding(0, 5, 6, 3),
            };
            _cmbModel = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDown,
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(52, 52, 60),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Margin = new Padding(0, 2, 0, 3),
            };

            var optionsPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0, 2, 0, 0),
            };
            _chkFollow = new CheckBox
            {
                Text = "Acompanhar CAD",
                Checked = BridgePlugin.FollowDrawing,
                AutoSize = true,
                ForeColor = Color.LightGray,
                Margin = new Padding(0, 2, 12, 0),
            };
            _chkFollow.CheckedChanged += (_, _) => BridgePlugin.FollowDrawing = _chkFollow.Checked;

            _chkThinking = new CheckBox
            {
                Text = "Mostrar raciocinio",
                Checked = true,
                AutoSize = true,
                ForeColor = Color.LightGray,
                Margin = new Padding(0, 2, 0, 0),
            };
            optionsPanel.Controls.Add(_chkFollow);
            optionsPanel.Controls.Add(_chkThinking);

            topBar.Controls.Add(lblAgent, 0, 0);
            topBar.Controls.Add(_cmbProvider, 1, 0);
            topBar.Controls.Add(_btnClear, 2, 0);
            topBar.Controls.Add(lblModel, 0, 1);
            topBar.Controls.Add(_cmbModel, 1, 1);
            topBar.SetColumnSpan(_cmbModel, 2);
            topBar.Controls.Add(optionsPanel, 0, 2);
            topBar.SetColumnSpan(optionsPanel, 3);

            // Status bar
            var statusBar = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 24,
                BackColor = Color.FromArgb(35, 35, 40),
                Padding = new Padding(6, 3, 6, 3),
            };
            _lblConnDot = new Label
            {
                Text = "●",
                Dock = DockStyle.Left,
                Width = 16,
                ForeColor = Color.Orange,
                Font = _fontSmall,
                TextAlign = ContentAlignment.MiddleCenter,
            };
            _lblStatus = new Label
            {
                Dock = DockStyle.Fill,
                Text = "Conectando ao backend...",
                ForeColor = Color.DarkGray,
                Font = _fontSmall,
                TextAlign = ContentAlignment.MiddleLeft,
            };
            statusBar.Controls.Add(_lblStatus);
            statusBar.Controls.Add(_lblConnDot);

            // Bottom input bar
            var bottomBar = new TableLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 72,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(8, 6, 8, 6),
                BackColor = Color.FromArgb(38, 38, 44),
            };
            bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _txtInput = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.FromArgb(48, 48, 56),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Margin = new Padding(0, 0, 6, 0),
            };
            _txtInput.KeyDown += async (_, e) =>
            {
                if (e.KeyCode == Keys.Enter && !e.Shift)
                {
                    e.SuppressKeyPress = true;
                    if (!_isBusy) await SendMessageAsync();
                }
                else if (e.KeyCode == Keys.Escape && _isBusy)
                {
                    e.SuppressKeyPress = true;
                    CancelActiveRequest();
                }
            };

            _btnSend = new Button
            {
                Text = "Enviar",
                Width = 80,
                Dock = DockStyle.Fill,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(0, 122, 204),
                ForeColor = Color.White,
                Margin = new Padding(0),
            };
            _btnSend.FlatAppearance.BorderSize = 0;
            _btnSend.Click += async (_, _) =>
            {
                if (_isBusy)
                {
                    CancelActiveRequest();
                    return;
                }
                await SendMessageAsync();
            };

            bottomBar.Controls.Add(_txtInput, 0, 0);
            bottomBar.Controls.Add(_btnSend, 1, 0);

            // History RichTextBox + ContextMenu
            _rtbHistory = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                BackColor = Color.FromArgb(24, 24, 28),
                ForeColor = Color.Gainsboro,
                DetectUrls = true,
                ScrollBars = RichTextBoxScrollBars.Vertical,
            };
            var ctxMenu = new ContextMenuStrip();
            ctxMenu.Items.Add("Copiar selecao", null, (_, _) =>
            {
                if (!string.IsNullOrEmpty(_rtbHistory.SelectedText))
                    Clipboard.SetText(_rtbHistory.SelectedText);
            });
            ctxMenu.Items.Add("Copiar tudo", null, (_, _) =>
            {
                if (!string.IsNullOrEmpty(_rtbHistory.Text))
                    Clipboard.SetText(_rtbHistory.Text);
            });
            _rtbHistory.ContextMenuStrip = ctxMenu;

            Controls.Add(_rtbHistory);
            Controls.Add(bottomBar);
            Controls.Add(statusBar);
            Controls.Add(topBar);

            _cmbProvider.SelectedIndexChanged += (_, _) =>
            {
                if (!_suppressProviderChanged)
                    PopulateModelsForSelectedProvider();
            };

            LoadDefaultProviders();

            BridgePlugin.OnBridgeAction += OnCadAction;
            ZwApp.DocumentManager.DocumentActivated += OnDocumentChanged;
            ZwApp.DocumentManager.DocumentCreated += OnDocumentChanged;

            _healthTimer = new System.Windows.Forms.Timer { Interval = 10000 };
            _healthTimer.Tick += async (_, _) => await RefreshConnectionStatusAsync();
            _healthTimer.Start();

            Disposed += (_, _) =>
            {
                BridgePlugin.OnBridgeAction -= OnCadAction;
                ZwApp.DocumentManager.DocumentActivated -= OnDocumentChanged;
                ZwApp.DocumentManager.DocumentCreated -= OnDocumentChanged;
                _healthTimer?.Stop();
                _healthTimer?.Dispose();
                _historyCts?.Cancel();
                _historyCts?.Dispose();
                _chatCts?.Cancel();
                _chatCts?.Dispose();
                _fontRegular?.Dispose();
                _fontBold?.Dispose();
                _fontItalic?.Dispose();
                _fontSmall?.Dispose();
            };

            _ = InitializePanelAsync();
        }

        private async Task InitializePanelAsync()
        {
            await LoadProvidersAsync();
            await LoadHistoryForActiveDocAsync(force: true);
        }

        private void LoadDefaultProviders()
        {
            _providers.Clear();
            _providers.Add(new ProviderItem
            {
                Id = "gemini",
                Name = "Gemini",
                Available = true,
                Models = new List<string> { "gemini-3.1-pro-preview", "gemini-3-flash-preview", "gemini-2.5-pro", "gemini-2.5-flash" },
            });
            _providers.Add(new ProviderItem
            {
                Id = "claude",
                Name = "Claude Code",
                Available = true,
                Models = new List<string> { "sonnet", "opus", "haiku", "claude-sonnet-4-6", "claude-opus-4-6", "claude-haiku-4-5" },
            });
            _providers.Add(new ProviderItem
            {
                Id = "codex",
                Name = "Codex",
                Available = true,
                Models = new List<string> { "gpt-6.2-sol", "gpt-6.2-astra", "gpt-6.1-terra", "gpt-5.4", "gpt-5.4-mini" },
            });
            _providers.Add(new ProviderItem
            {
                Id = "opencode",
                Name = "OpenCode",
                Available = true,
                Models = new List<string>(),
            });
            _providers.Add(new ProviderItem
            {
                Id = "deepseek",
                Name = "DeepSeek (Harness)",
                Available = true,
                Models = new List<string> { "deepseek-chat", "deepseek-reasoner" },
            });
            BindProvidersToCombo();
        }

        private void BindProvidersToCombo()
        {
            _suppressProviderChanged = true;
            try
            {
                string currentId = (_cmbProvider.SelectedItem as ProviderItem)?.Id ?? _savedProvider ?? "gemini";
                _cmbProvider.Items.Clear();
                int selectedIdx = 0;
                for (int i = 0; i < _providers.Count; i++)
                {
                    _cmbProvider.Items.Add(_providers[i]);
                    if (string.Equals(_providers[i].Id, currentId, StringComparison.OrdinalIgnoreCase))
                        selectedIdx = i;
                }
                if (_cmbProvider.Items.Count > 0)
                    _cmbProvider.SelectedIndex = selectedIdx;
            }
            finally
            {
                _suppressProviderChanged = false;
            }
            PopulateModelsForSelectedProvider(_savedModel);
        }

        private void PopulateModelsForSelectedProvider(string preferredModel = null)
        {
            var item = _cmbProvider.SelectedItem as ProviderItem;
            _cmbModel.Items.Clear();
            _cmbModel.Items.Add(AutoModelLabel);
            if (item != null)
            {
                foreach (var m in item.Models)
                {
                    if (!string.IsNullOrWhiteSpace(m) && !_cmbModel.Items.Contains(m))
                        _cmbModel.Items.Add(m);
                }
            }

            if (!string.IsNullOrWhiteSpace(preferredModel))
            {
                int idx = _cmbModel.Items.IndexOf(preferredModel);
                if (idx >= 0) _cmbModel.SelectedIndex = idx;
                else _cmbModel.Text = preferredModel;
            }
            else
            {
                _cmbModel.SelectedIndex = 0;
            }
        }

        private async Task LoadProvidersAsync()
        {
            try
            {
                Dictionary<string, object> data = null;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        data = await Task.Run(() =>
                        {
                            EnsureChatBackendRunning();
                            var req = (HttpWebRequest)WebRequest.Create(ProvidersUrl);
                            req.Timeout = 4000;
                            using var resp = (HttpWebResponse)req.GetResponse();
                            using var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8);
                            return Json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                        });
                        if (data != null && data.ContainsKey("providers"))
                            break;
                    }
                    catch when (attempt < 2)
                    {
                        await Task.Delay(500);
                    }
                }

                if (data != null && data.TryGetValue("providers", out var pObj) && pObj is ArrayList arr && arr.Count > 0)
                {
                    _providers.Clear();
                    foreach (var entry in arr)
                    {
                        if (entry is Dictionary<string, object> pd)
                        {
                            var pi = new ProviderItem
                            {
                                Id = pd.TryGetValue("id", out var idv) ? idv?.ToString() ?? "" : "",
                                Name = pd.TryGetValue("name", out var nv) ? nv?.ToString() ?? "" : "",
                                Available = pd.TryGetValue("available", out var av) && av != null && Convert.ToBoolean(av),
                                DefaultModel = pd.TryGetValue("default_model", out var dmv) ? dmv?.ToString() ?? "" : "",
                            };
                            if (pd.TryGetValue("models", out var mv) && mv is ArrayList ml)
                            {
                                foreach (var m in ml)
                                {
                                    var ms = m?.ToString();
                                    if (!string.IsNullOrWhiteSpace(ms)) pi.Models.Add(ms);
                                }
                            }
                            _providers.Add(pi);
                        }
                    }

                    if (data.TryGetValue("saved", out var sObj) && sObj is Dictionary<string, object> sd)
                    {
                        _savedProvider = sd.TryGetValue("provider", out var sp) ? sp?.ToString() : null;
                        _savedModel = sd.TryGetValue("model", out var sm) ? sm?.ToString() : null;
                    }

                    _providersLoadedFromBackend = true;
                    if (!IsDisposed)
                    {
                        BeginInvoke(new Action(() =>
                        {
                            BindProvidersToCombo();
                            SetConnectionBadge(true, null);
                        }));
                    }
                }
            }
            catch
            {
                if (!IsDisposed)
                    BeginInvoke(new Action(() => SetConnectionBadge(false, "Backend offline (usando padroes)")));
            }
        }

        private void SetConnectionBadge(bool connected, string statusOverride)
        {
            if (IsDisposed) return;
            _lblConnDot.ForeColor = connected ? Color.MediumSpringGreen : Color.OrangeRed;
            if (!string.IsNullOrEmpty(statusOverride) && !_isBusy)
                _lblStatus.Text = statusOverride;
        }

        private async Task RefreshConnectionStatusAsync()
        {
            if (IsDisposed) return;
            var state = await Task.Run(() => ProbeBackendState());
            if (state != BackendState.Ready && !_isBusy)
            {
                SetConnectionBadge(false, state == BackendState.Stale
                    ? "Backend desatualizado - reiniciando..."
                    : "Backend desconectado - tentando reconectar...");
                bool ok = await Task.Run(() =>
                {
                    try { EnsureChatBackendRunning(); return ProbeBackendState() == BackendState.Ready; }
                    catch { return false; }
                });
                if (ok)
                    await LoadProvidersAsync();
            }
            else if (state == BackendState.Ready)
            {
                SetConnectionBadge(true, null);
                if (!_providersLoadedFromBackend)
                    await LoadProvidersAsync();
            }
        }

        private enum BackendState
        {
            Offline,
            Stale,
            Ready,
        }

        private static BackendState ProbeBackendState()
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(HealthUrl);
                req.Timeout = 1200;
                using var resp = (HttpWebResponse)req.GetResponse();
                if (resp.StatusCode != HttpStatusCode.OK)
                    return BackendState.Offline;
                using var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8);
                var data = Json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                bool hasVersion = data != null && data.TryGetValue("version", out var v) && !string.IsNullOrWhiteSpace(v?.ToString());
                if (!hasVersion)
                    return BackendState.Stale;

                var provReq = (HttpWebRequest)WebRequest.Create(ProvidersUrl);
                provReq.Timeout = 1200;
                using var provResp = (HttpWebResponse)provReq.GetResponse();
                return provResp.StatusCode == HttpStatusCode.OK ? BackendState.Ready : BackendState.Stale;
            }
            catch (WebException wex) when (wex.Response is HttpWebResponse httpResp && httpResp.StatusCode == HttpStatusCode.NotFound)
            {
                return BackendState.Stale;
            }
            catch
            {
                return BackendState.Offline;
            }
        }

        private static void KillStaleChatBackends()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Process -Filter \\\"Name like 'python%'\\\" | Where-Object { $_.CommandLine -like '*chat_backend.py*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi);
                p?.WaitForExit(3000);
                Thread.Sleep(350);
            }
            catch { }
        }

        private static void EnsureChatBackendRunning()
        {
            var state = ProbeBackendState();
            if (state == BackendState.Ready) return;

            BackendStartLock.Wait();
            try
            {
                state = ProbeBackendState();
                if (state == BackendState.Ready) return;
                if (state == BackendState.Stale)
                    KillStaleChatBackends();

                var (pythonExe, backendScript, rootDir) = ResolveBackendPaths();
                var psi = new ProcessStartInfo
                {
                    FileName = pythonExe,
                    Arguments = $"\"{backendScript}\"",
                    WorkingDirectory = rootDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                Process.Start(psi);

                // Poll /health + /providers with backoff up to ~8 seconds
                for (int i = 0; i < 20; i++)
                {
                    Thread.Sleep(400);
                    if (ProbeBackendState() == BackendState.Ready) return;
                }
            }
            finally
            {
                BackendStartLock.Release();
            }
        }

        private void OnCadAction(string actionText)
        {
            AppendStyledLine("CAD", actionText, Color.MediumSpringGreen, Color.Silver, _fontBold, _fontRegular, false);
        }

        private void OnDocumentChanged(object sender, DocumentCollectionEventArgs e)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => _ = LoadHistoryForActiveDocAsync(force: false)));
                return;
            }
            _ = LoadHistoryForActiveDocAsync(force: false);
        }

        private static (string docPath, string docName) GetActiveDocInfo()
        {
            var doc = ZwApp.DocumentManager.MdiActiveDocument;
            string fullPath = doc?.Name ?? "";
            string fileName = string.IsNullOrEmpty(fullPath) ? "Drawing1.dwg" : Path.GetFileName(fullPath);
            return (fullPath, fileName);
        }

        private void AppendStyledLine(string tag, string msg, Color tagColor, Color bodyColor, Font tagFont, Font bodyFont, bool extraBlankLine = true)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => AppendStyledLine(tag, msg, tagColor, bodyColor, tagFont, bodyFont, extraBlankLine)));
                return;
            }
            _rtbHistory.SelectionStart = _rtbHistory.TextLength;
            if (!string.IsNullOrEmpty(tag))
            {
                _rtbHistory.SelectionColor = tagColor;
                _rtbHistory.SelectionFont = tagFont;
                _rtbHistory.AppendText($"[{tag}] ");
            }
            _rtbHistory.SelectionColor = bodyColor;
            _rtbHistory.SelectionFont = bodyFont;
            _rtbHistory.AppendText((msg ?? "") + Environment.NewLine + (extraBlankLine ? Environment.NewLine : ""));
            _rtbHistory.ScrollToCaret();
        }

        private void AppendRawText(string text, Color color, Font font)
        {
            if (IsDisposed || string.IsNullOrEmpty(text)) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => AppendRawText(text, color, font)));
                return;
            }
            _rtbHistory.SelectionStart = _rtbHistory.TextLength;
            _rtbHistory.SelectionColor = color;
            _rtbHistory.SelectionFont = font;
            _rtbHistory.AppendText(text);
            _rtbHistory.ScrollToCaret();
        }

        private void AppendLine(string sender, string msg, Color color)
        {
            AppendStyledLine(sender, msg, color, Color.Gainsboro, _fontBold, _fontRegular, true);
        }

        private static string DisplayProvider(string provider)
        {
            return (provider ?? "").ToLowerInvariant() switch
            {
                "claude" => "Claude Code",
                "codex" => "Codex",
                "opencode" => "OpenCode",
                "deepseek" => "DeepSeek (Harness)",
                _ => "Gemini",
            };
        }

        private async Task LoadHistoryForActiveDocAsync(bool force)
        {
            var (docPath, docName) = GetActiveDocInfo();
            string key = $"{docPath}|{docName}";
            if (!force && string.Equals(key, _loadedDocKey, StringComparison.OrdinalIgnoreCase))
                return;

            _historyCts?.Cancel();
            _historyCts?.Dispose();
            var cts = new CancellationTokenSource();
            _historyCts = cts;
            var ct = cts.Token;

            _loadedDocKey = key;
            _rtbHistory.Clear();
            _lblStatus.Text = $"Arquivo: {docName}";

            try
            {
                var messages = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    EnsureChatBackendRunning();
                    ct.ThrowIfCancellationRequested();
                    string url = $"{HistoryUrl}?doc_path={Uri.EscapeDataString(docPath)}&doc_name={Uri.EscapeDataString(docName)}";
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Timeout = 4000;
                    using var resp = (HttpWebResponse)req.GetResponse();
                    using var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8);
                    var data = Json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                    if (data != null && data.TryGetValue("messages", out var msgsObj) && msgsObj is ArrayList list)
                        return list;
                    return new ArrayList();
                }, ct);

                if (ct.IsCancellationRequested || IsDisposed) return;

                SetConnectionBadge(true, $"Pronto ({docName})");

                if (messages.Count == 0)
                {
                    AppendLine("Sistema", $"Mini-chat pronto para '{docName}'. O historico deste arquivo sera salvo automaticamente.", Color.MediumAquamarine);
                }
                else
                {
                    AppendLine("Sistema", $"Historico restaurado para '{docName}' ({messages.Count} mensagens).", Color.MediumAquamarine);
                    foreach (var item in messages)
                    {
                        if (item is Dictionary<string, object> m)
                        {
                            string role = m.TryGetValue("role", out var r) ? r?.ToString() : "user";
                            string text = m.TryGetValue("text", out var t) ? t?.ToString() : "";
                            string prov = m.TryGetValue("provider", out var p) ? p?.ToString() : "gemini";
                            if (role == "user")
                                AppendLine("Voce", text, Color.DeepSkyBlue);
                            else
                                AppendLine(DisplayProvider(prov), text, Color.Gold);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch
            {
                if (!ct.IsCancellationRequested && !IsDisposed)
                {
                    SetConnectionBadge(false, $"Offline ({docName})");
                    AppendLine("Sistema", $"Mini-chat pronto para '{docName}'.", Color.MediumAquamarine);
                }
            }
        }

        private async Task ClearHistoryAsync()
        {
            var (docPath, docName) = GetActiveDocInfo();
            _rtbHistory.Clear();
            try
            {
                await Task.Run(() =>
                {
                    EnsureChatBackendRunning();
                    var payload = Json.Serialize(new Dictionary<string, object>
                    {
                        ["doc_path"] = docPath,
                        ["doc_name"] = docName,
                    });
                    byte[] bytes = Encoding.UTF8.GetBytes(payload);
                    var req = (HttpWebRequest)WebRequest.Create(ClearUrl);
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.Timeout = 4000;
                    req.ContentLength = bytes.Length;
                    using (var st = req.GetRequestStream()) st.Write(bytes, 0, bytes.Length);
                    using var resp = (HttpWebResponse)req.GetResponse();
                });
                AppendLine("Sistema", $"Historico de '{docName}' limpo.", Color.MediumAquamarine);
            }
            catch (Exception ex)
            {
                AppendLine("Erro", ex.Message, Color.OrangeRed);
            }
        }

        private void CancelActiveRequest()
        {
            try { _chatCts?.Cancel(); } catch { }
            try { _activeRequest?.Abort(); } catch { }

            var (docPath, docName) = GetActiveDocInfo();
            _ = Task.Run(() =>
            {
                try
                {
                    var payload = Json.Serialize(new Dictionary<string, object>
                    {
                        ["doc_path"] = docPath,
                        ["doc_name"] = docName,
                    });
                    byte[] bytes = Encoding.UTF8.GetBytes(payload);
                    var req = (HttpWebRequest)WebRequest.Create(CancelUrl);
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.Timeout = 2000;
                    req.ContentLength = bytes.Length;
                    using (var st = req.GetRequestStream()) st.Write(bytes, 0, bytes.Length);
                    using var resp = (HttpWebResponse)req.GetResponse();
                }
                catch { }
            });
        }

        private async Task SendMessageAsync()
        {
            string prompt = _txtInput.Text.Trim();
            if (string.IsNullOrEmpty(prompt)) return;

            var (docPath, docName) = GetActiveDocInfo();
            var provItem = _cmbProvider.SelectedItem as ProviderItem;
            string providerDisplay = provItem?.Name ?? "Gemini";
            string provider = provItem?.Id ?? "gemini";
            string rawModel = _cmbModel.Text?.Trim() ?? "";
            string selectedModel = string.Equals(rawModel, AutoModelLabel, StringComparison.OrdinalIgnoreCase) ? "" : rawModel;

            _txtInput.Clear();
            AppendLine("Voce", prompt, Color.DeepSkyBlue);

            _isBusy = true;
            _btnSend.Text = "Cancelar";
            _btnSend.BackColor = Color.FromArgb(180, 60, 60);
            _lblStatus.Text = $"Consultando {providerDisplay} ({docName})...";

            var cts = new CancellationTokenSource();
            _chatCts = cts;
            var ct = cts.Token;

            string docCtx = string.IsNullOrEmpty(docPath)
                ? $"Desenho ativo (nao salvo): {docName}"
                : $"Desenho ativo: {docName} ({docPath})";

            var payloadDict = new Dictionary<string, object>
            {
                ["provider"] = provider,
                ["model"] = selectedModel,
                ["prompt"] = prompt,
                ["context"] = docCtx,
                ["doc_path"] = docPath,
                ["doc_name"] = docName,
            };

            bool streamedAnyDelta = false;
            bool startedReplyHeader = false;
            bool finishedWithDone = false;

            try
            {
                await Task.Run(() =>
                {
                    EnsureChatBackendRunning();
                    ct.ThrowIfCancellationRequested();

                    byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(payloadDict));
                    var req = (HttpWebRequest)WebRequest.Create(ChatStreamUrl);
                    _activeRequest = req;
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.Timeout = 610000;
                    req.ReadWriteTimeout = 610000;
                    req.ContentLength = bytes.Length;
                    using (var st = req.GetRequestStream()) st.Write(bytes, 0, bytes.Length);

                    using var resp = (HttpWebResponse)req.GetResponse();
                    using var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8);

                    string line;
                    while (!ct.IsCancellationRequested && (line = sr.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        Dictionary<string, object> evt;
                        try { evt = Json.Deserialize<Dictionary<string, object>>(line); }
                        catch { continue; }
                        if (evt == null) continue;

                        string type = evt.TryGetValue("type", out var tv) ? tv?.ToString() ?? "" : "";
                        switch (type)
                        {
                            case "status":
                            {
                                string stText = evt.TryGetValue("text", out var v) ? v?.ToString() ?? "" : "";
                                if (!string.IsNullOrEmpty(stText) && !IsDisposed)
                                    BeginInvoke(new Action(() => _lblStatus.Text = stText));
                                break;
                            }
                            case "thinking":
                            {
                                string thText = evt.TryGetValue("text", out var v) ? v?.ToString() ?? "" : "";
                                if (!string.IsNullOrEmpty(thText))
                                {
                                    bool show = false;
                                    if (!IsDisposed)
                                        Invoke(new Action(() => show = _chkThinking.Checked));
                                    if (show)
                                        AppendStyledLine("Pensando", thText, Color.MediumPurple, Color.Plum, _fontItalic, _fontItalic, false);
                                }
                                break;
                            }
                            case "tool_start":
                            {
                                string tool = evt.TryGetValue("tool", out var t) ? t?.ToString() ?? "tool" : "tool";
                                string args = evt.TryGetValue("args", out var a) ? a?.ToString() ?? "" : "";
                                string msg = string.IsNullOrWhiteSpace(args) ? tool : $"{tool}({args})";
                                AppendStyledLine("Tool", $"-> {msg}", Color.DeepSkyBlue, Color.LightSkyBlue, _fontBold, _fontSmall, false);
                                break;
                            }
                            case "tool_end":
                            {
                                string tool = evt.TryGetValue("tool", out var t) ? t?.ToString() ?? "tool" : "tool";
                                bool ok = !evt.TryGetValue("ok", out var ov) || ov == null || Convert.ToBoolean(ov);
                                string summary = evt.TryGetValue("summary", out var sv) ? sv?.ToString() ?? "" : "";
                                string prefix = ok ? "OK" : "ERRO";
                                Color c = ok ? Color.MediumSpringGreen : Color.OrangeRed;
                                AppendStyledLine("Tool", $"{prefix} {tool}: {summary}", c, Color.Silver, _fontBold, _fontSmall, false);
                                break;
                            }
                            case "delta":
                            {
                                string delta = evt.TryGetValue("text", out var v) ? v?.ToString() ?? "" : "";
                                if (!string.IsNullOrEmpty(delta))
                                {
                                    if (!startedReplyHeader)
                                    {
                                        startedReplyHeader = true;
                                        AppendRawText($"[{providerDisplay}] ", Color.Gold, _fontBold);
                                    }
                                    streamedAnyDelta = true;
                                    AppendRawText(delta, Color.Gainsboro, _fontRegular);
                                }
                                break;
                            }
                            case "done":
                            {
                                finishedWithDone = true;
                                string reply = evt.TryGetValue("reply", out var v) ? v?.ToString() ?? "" : "";
                                if (streamedAnyDelta)
                                {
                                    AppendRawText(Environment.NewLine + Environment.NewLine, Color.Gainsboro, _fontRegular);
                                }
                                else if (!string.IsNullOrEmpty(reply))
                                {
                                    AppendLine(providerDisplay, reply, Color.Gold);
                                }
                                break;
                            }
                            case "error":
                            {
                                string err = evt.TryGetValue("error", out var v) ? v?.ToString() ?? "Erro desconhecido" : "Erro desconhecido";
                                AppendLine("Erro", err, Color.OrangeRed);
                                finishedWithDone = true;
                                break;
                            }
                        }
                    }
                }, ct);

                if (!finishedWithDone && streamedAnyDelta)
                    AppendRawText(Environment.NewLine + Environment.NewLine, Color.Gainsboro, _fontRegular);

                SetConnectionBadge(true, $"Pronto ({docName})");
            }
            catch (OperationCanceledException)
            {
                AppendLine("Sistema", "Consulta cancelada pelo usuario.", Color.Orange);
                _lblStatus.Text = "Cancelado";
            }
            catch (WebException wex) when (wex.Status == WebExceptionStatus.RequestCanceled || ct.IsCancellationRequested)
            {
                AppendLine("Sistema", "Consulta cancelada pelo usuario.", Color.Orange);
                _lblStatus.Text = "Cancelado";
            }
            catch (WebException wex) when (wex.Response is HttpWebResponse httpResp && httpResp.StatusCode == HttpStatusCode.NotFound)
            {
                // Fallback to legacy synchronous /chat if backend doesn't have /chat/stream
                try
                {
                    string reply = await Task.Run(() =>
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(payloadDict));
                        var req = (HttpWebRequest)WebRequest.Create(ChatUrl);
                        _activeRequest = req;
                        req.Method = "POST";
                        req.ContentType = "application/json; charset=utf-8";
                        req.Timeout = 610000;
                        req.ContentLength = bytes.Length;
                        using (var st = req.GetRequestStream()) st.Write(bytes, 0, bytes.Length);
                        using var resp = (HttpWebResponse)req.GetResponse();
                        using var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8);
                        var resDict = Json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                        return resDict != null && resDict.TryGetValue("reply", out var r) ? r?.ToString() ?? "" : "";
                    }, ct);
                    AppendLine(providerDisplay, reply, Color.Gold);
                    SetConnectionBadge(true, $"Pronto ({docName})");
                }
                catch (Exception ex2)
                {
                    AppendLine("Erro", ex2.Message, Color.OrangeRed);
                    _lblStatus.Text = "Erro na consulta";
                }
            }
            catch (WebException wex) when (wex.Response != null)
            {
                using var sr = new StreamReader(wex.Response.GetResponseStream(), Encoding.UTF8);
                AppendLine("Erro", sr.ReadToEnd(), Color.OrangeRed);
                _lblStatus.Text = "Erro na consulta";
            }
            catch (Exception ex)
            {
                AppendLine("Erro", ex.Message, Color.OrangeRed);
                SetConnectionBadge(false, "Erro de conexao");
            }
            finally
            {
                _activeRequest = null;
                _chatCts = null;
                cts.Dispose();
                _isBusy = false;
                if (!IsDisposed)
                {
                    _btnSend.Text = "Enviar";
                    _btnSend.BackColor = Color.FromArgb(0, 122, 204);
                }
            }
        }
    }

    public static class ChatPaletteHost
    {
        private static PaletteSet _paletteSet;

        public static void Show()
        {
            if (_paletteSet == null)
            {
                _paletteSet = new PaletteSet("CAD AI Chat for ZWCAD", new Guid("7E4F3D21-8A4B-4C92-B2F1-9A0C12345678"))
                {
                    Style = PaletteSetStyles.ShowCloseButton | PaletteSetStyles.ShowAutoHideButton | PaletteSetStyles.Snappable,
                    MinimumSize = new Size(340, 460),
                    Size = new Size(400, 640),
                    DockEnabled = DockSides.Left | DockSides.Right | DockSides.None,
                };
                _paletteSet.Add("Mini Chat", new ChatPanelControl());
            }
            _paletteSet.Visible = true;
        }
    }
}
