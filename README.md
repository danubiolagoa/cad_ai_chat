# CAD AI Chat for ZWCAD

Mini-chat embutido no **ZWCAD 2025** conectado a agentes de IA locais (`Gemini / Antigravity`, `Claude Code`, `Codex`, `OpenCode` e `DeepSeek Harness`) com streaming em tempo real (raciocínio + execução de ferramentas) e um servidor **MCP** com **61 ferramentas** para leitura, desenho 2D/3D, anotação, organização, AutoLISP e geração de relatórios (Excel, Word e PDF).

## Aviso Legal e Marcas Registradas / Trademark & Legal Disclaimer

- Este é um **projeto open-source independente e não oficial**, sem qualquer afiliação, patrocínio ou endosso da **ZWSOFT CO., LTD.**
- **ZWCAD®** e **ZWSOFT®** são marcas registradas da **ZWSOFT CO., LTD.** Todos os demais nomes de produtos e marcas mencionados pertencem aos seus respectivos proprietários.
- **Nenhuma DLL ou binário proprietário do ZWCAD é redistribuído neste repositório.** Cada usuário compila a bridge `.NET` localmente contra a sua própria instalação licenciada do ZWCAD 2025.
- Licenciado sob a [MIT License](LICENSE).

## Pré-requisitos

- **Windows** (10/11, 64-bit)
- **ZWCAD 2025 Pro** instalado (padrão: `C:\Program Files\ZWSOFT\ZWCAD 2025\`) — é necessário que a edição tenha suporte completo a **AutoLISP/Visual LISP, API .NET (`NETLOAD`) e COM** (edições básicas/Standard ou LT sem suporte a LISP e `.NET` não são compatíveis)
- **Python 3.11+** (recomendado [`uv`](https://docs.astral.sh/uv/))
- **.NET SDK** (com suporte a `net48` / .NET Framework 4.8) para compilar a bridge C#
- Pelo menos um provedor de IA configurado (veja abaixo)

## Instalação

1. Clone o repositório:
   ```powershell
   git clone <url-do-repositorio>
   cd ZWCAD-AI-Chat
   ```

2. Instale as dependências Python (inclui `mcp`, `pywin32`, `openpyxl`, `python-docx` e `reportlab`):
   ```powershell
   uv sync
   # ou com pip:
   pip install -e .
   ```

3. Compile a bridge .NET (`ZwcadMcpBridge.dll`):
   ```powershell
   dotnet build bridge/ZwcadMcpBridge.csproj -c Release
   ```
   *(Se o ZWCAD já estiver aberto com a DLL carregada, feche-o antes de recompilar para liberar o arquivo `bridge\bin\Release\net48\ZwcadMcpBridge.dll`.)*

## Carregando no ZWCAD 2025

1. No ZWCAD, abra `OPTIONS` -> aba **Files** -> **Support File Search Path** e adicione a pasta do repositório (ex.: `C:\ZWCAD-AI-Chat`).
   - *(Opcional)* Defina a variável de ambiente `ZWCAD_AI_CHAT_DIR` apontando para a pasta do projeto caso prefira não depender do Support Path.
2. Execute o comando `APPLOAD` e carregue `zwcad_mcp_autoload.lsp` (adicione à **Startup Suite** para carregar automaticamente ao iniciar o ZWCAD).
3. Comandos disponíveis no ZWCAD:
   - **`MCPCHAT`** — abre/alterna a paleta lateral do Mini-Chat AI
   - **`MCPSTATUS`** — exibe o status da bridge HTTP (porta `18432`) e do backend
   - **`MCPLOAD`** — tenta carregar/recarregar `ZwcadMcpBridge.dll` manualmente
   - **`MCPHELP`** — exibe o resumo de status e a lista de comandos

## Configuração dos Provedores de IA

A paleta consulta `GET /providers` no `chat_backend.py` (porta `18434`) para detectar automaticamente quais provedores e modelos estão disponíveis na máquina:

| Provedor | Como habilitar | Observações |
| --- | --- | --- |
| **Gemini / Antigravity** | CLI `agy` ou `gemini` instalado no `PATH` | Usa `agy` por padrão; fallback para `gemini` com `--output-format stream-json` |
| **Claude Code** | CLI `claude` instalado e autenticado | Streaming de `thinking`, `tool_use` e texto com sessão persistente por DWG |
| **Codex** | CLI `codex` instalado e autenticado | Descobre modelos em `~/.codex/models_cache.json` e usa `codex exec --json` |
| **OpenCode** | CLI `opencode` instalado e autenticado | Descobre modelos via `opencode models` |
| **DeepSeek (Harness)** | CLI `dsh` instalado e autenticado **ou** `DEEPSEEK_API_KEY` | Usa `dsh --profile headless --json` (com `--patch` automático para `deepseek-account` / `deepseek-official`) ou fallback nativo via API OpenAI-compatible (`DEEPSEEK_BASE_URL` opcional) |

Você também pode digitar qualquer nome de modelo customizado diretamente no seletor de modelos da paleta.

## Ferramentas MCP Disponíveis (61 tools)

O arquivo `server.py` expõe **61 ferramentas** via MCP (`stdio`) preferindo a bridge in-process `.NET` (porta `18432`) com fallback COM/ActiveX automático quando aplicável:

- **Conexão & Documentos**: `zwcad_connect`, `zwcad_list_documents`, `zwcad_open_document`, `zwcad_new_document`, `zwcad_save_document`, `zwcad_get_drawing_info`, `zwcad_undo`, `zwcad_redo`, `zwcad_purge`.
- **Desenho 2D & Anotação**: `zwcad_draw_line`, `zwcad_draw_polyline`, `zwcad_draw_rectangle`, `zwcad_draw_polygon`, `zwcad_draw_circle`, `zwcad_draw_arc`, `zwcad_draw_ellipse`, `zwcad_draw_spline`, `zwcad_draw_text`, `zwcad_draw_mtext`, `zwcad_draw_hatch`, `zwcad_draw_dimension`.
- **Modelagem 3D & Sólidos**: `zwcad_draw_3dpolyline`, `zwcad_create_3d_solid` (`box`, `cylinder`, `sphere`, `cone`, `wedge`, `torus`), `zwcad_extrude` (altura/ângulo ou ao longo de caminho), `zwcad_boolean_3d` (`union`, `subtract`, `intersect`).
- **Edição, Seleção & Inspeção**: `zwcad_query_entities`, `zwcad_get_selection`, `zwcad_set_selection`, `zwcad_get_entity_properties`, `zwcad_measure_entities`, `zwcad_modify_entity` (layer, cor, linetype, lineweight, linetype_scale, texto, raio), `zwcad_transform_entities` (`move`, `rotate`, `scale`, `mirror`), `zwcad_copy_entities`, `zwcad_offset_entity`, `zwcad_explode_entity`, `zwcad_divide_entity`, `zwcad_array_entities` (`rectangular`, `polar`), `zwcad_delete_entities`.
- **Layers, Blocos, Estilos & Escalas**: `zwcad_list_layers`, `zwcad_set_layer`, `zwcad_manage_layer` (on/off, freeze, lock, cor, linetype, lineweight, plot, descrição, excluir), `zwcad_list_blocks`, `zwcad_create_block`, `zwcad_insert_block`, `zwcad_manage_dimstyle`, `zwcad_manage_linetype`, `zwcad_manage_textstyle`, `zwcad_manage_scales`.
- **UCS, Vistas, Viewports & Layouts**: `zwcad_manage_ucs`, `zwcad_manage_views`, `zwcad_manage_viewports`, `zwcad_manage_layouts`, `zwcad_zoom_extents`, `zwcad_zoom_entities`.
- **AutoLISP & Comandos**: `zwcad_send_command`, `zwcad_list_lisps`, `zwcad_load_lisp`, `zwcad_run_lisp`.
- **Exportação & Relatórios**: `zwcad_export_quantities_excel` (`.xlsx` via `openpyxl`), `zwcad_generate_report_docx` (`.docx` via `python-docx`), `zwcad_generate_report_pdf` (`.pdf` via `reportlab`).

## Adaptação para outros CADs / Requisitos do CAD

Este projeto foi desenvolvido originalmente para **ZWCAD 2025 Pro**. Caso você queira portá-lo para outro software CAD (como **AutoCAD**, **BricsCAD Pro/Ultimate**, **GstarCAD Pro**, etc.), será necessário adaptar as referências e namespaces do projeto para o SDK do seu CAD — lembrando que **edições básicas/Standard ou LT sem suporte a LISP, API `.NET` (`NETLOAD`) e COM não são compatíveis**.

Para rodar o AI Chat, o software CAD de destino precisa oferecer suporte completo a **LISP, API .NET e COM**:

1. **API .NET (C# / .NET Framework 4.8)** compatível com `DatabaseServices`, `ApplicationServices` e `Runtime` — substituindo as referências `ZwDatabaseMgd.dll` e `ZwManaged.dll` em `bridge/ZwcadMcpBridge.csproj` e os namespaces `ZwSoft.ZwCAD.*` pelos equivalentes do seu CAD (ex.: `Autodesk.AutoCAD.*`, `Teigha.*` / `Bricscad.*`, `GrxCAD.*`).
2. **Painel acoplável (`PaletteSet` / WinForms)** para hospedar a interface do chat (`ChatPaletteControl`) diretamente dentro da janela do CAD.
3. **AutoLISP / Visual LISP com `NETLOAD`** (ou comando equivalente de carregamento de assemblies .NET) para o carregamento automático via `zwcad_mcp_autoload.lsp`.
4. **Interface COM / ActiveX** *(opcional, usada como fallback em `server.py`)* — ajustando os `PROG_IDS` (atualmente `ZWCAD.Application.2025` / `ZWCAD.Application`) para o ProgID do CAD utilizado.
