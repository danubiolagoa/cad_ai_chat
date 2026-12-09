;; Auto-load ZwcadMcpBridge.dll once per ZWCAD session (portable)
(vl-load-com)

(defun _zwcad-mcp-resolve-base-dir ( / lsp-path env-dir dir)
  (setq lsp-path (findfile "zwcad_mcp_autoload.lsp"))
  (cond
    (lsp-path
     (setq dir (vl-string-right-trim "\\/" (vl-filename-directory lsp-path)))
     (if (and dir (/= dir ""))
       (setenv "ZWCAD_AI_CHAT_DIR" dir)
     )
     dir
    )
    (T
     (setq env-dir (getenv "ZWCAD_AI_CHAT_DIR"))
     (if (and env-dir (/= env-dir ""))
       (vl-string-right-trim "\\/" env-dir)
       nil
     )
    )
  )
)

(defun _zwcad-mcp-find-dll (base-dir / candidates found)
  (setq candidates
    (if base-dir
      (list
        (strcat base-dir "\\bridge\\bin\\Release\\net48\\ZwcadMcpBridge.dll")
        (strcat base-dir "\\bridge\\bin\\Debug\\net48\\ZwcadMcpBridge.dll")
        (strcat base-dir "\\bridge\\bin\\x64\\Release\\net48\\ZwcadMcpBridge.dll")
        (strcat base-dir "\\ZwcadMcpBridge.dll")
      )
      nil
    )
  )
  (while (and candidates (not found))
    (setq found (findfile (car candidates)))
    (setq candidates (cdr candidates))
  )
  (if (not found)
    (setq found (findfile "ZwcadMcpBridge.dll"))
  )
  found
)

(defun _zwcad-mcp-autoload (verbose / *error* old-cmdecho base-dir dll-path res)
  (defun *error* (msg)
    (if old-cmdecho (setvar "CMDECHO" old-cmdecho))
    (if (and msg (not (wcmatch (strcase msg) "*BREAK*,*CANCEL*,*EXIT*")))
      (princ (strcat "\n[CAD AI Chat for ZWCAD] Erro ao carregar bridge: " msg "\n"))
    )
    (princ)
  )

  (if (vl-bb-ref "zwcad-mcp-bridge-loaded")
    (if verbose
      (princ
        (strcat
          "\n[CAD AI Chat for ZWCAD] Bridge ja carregada nesta sessao: "
          (cond ((vl-bb-ref "zwcad-mcp-bridge-dll")) ("(caminho desconhecido)"))
          "\n"
        )
      )
    )
    (progn
      (setq base-dir (_zwcad-mcp-resolve-base-dir))
      (setq dll-path (_zwcad-mcp-find-dll base-dir))
      (if (not dll-path)
        (princ
          (strcat
            "\n[CAD AI Chat for ZWCAD] ZwcadMcpBridge.dll nao encontrada."
            "\n[CAD AI Chat for ZWCAD] Adicione a pasta do projeto ao Support File Search Path do ZWCAD ou defina ZWCAD_AI_CHAT_DIR, e execute MCPLOAD.\n"
          )
        )
        (progn
          (setq old-cmdecho (getvar "CMDECHO"))
          (setvar "CMDECHO" 0)
          (setq res
            (vl-catch-all-apply
              (function (lambda () (command "._NETLOAD" dll-path)))
              nil
            )
          )
          (setvar "CMDECHO" old-cmdecho)
          (setq old-cmdecho nil)
          (if (vl-catch-all-error-p res)
            (princ
              (strcat
                "\n[CAD AI Chat for ZWCAD] Falha no NETLOAD ("
                (vl-catch-all-error-message res)
                "). Execute MCPLOAD para tentar novamente.\n"
              )
            )
            (progn
              (vl-bb-set "zwcad-mcp-bridge-loaded" T)
              (vl-bb-set "zwcad-mcp-bridge-dll" dll-path)
              (princ
                (strcat
                  "\n[CAD AI Chat for ZWCAD] Bridge carregada: " dll-path
                  "\n[CAD AI Chat for ZWCAD] Digite MCPCHAT para abrir o chat ou MCPHELP para ver os comandos.\n"
                )
              )
            )
          )
        )
      )
    )
  )
  (princ)
)

(defun c:MCPLOAD ()
  (_zwcad-mcp-autoload T)
)

(defun c:MCPHELP ( / loaded dll-path base-dir)
  (setq loaded (vl-bb-ref "zwcad-mcp-bridge-loaded"))
  (setq dll-path (vl-bb-ref "zwcad-mcp-bridge-dll"))
  (setq base-dir (_zwcad-mcp-resolve-base-dir))
  (princ "\n=== CAD AI Chat for ZWCAD ===")
  (princ (strcat "\nStatus da bridge : " (if loaded "Carregada" "Nao carregada")))
  (princ (strcat "\nDiretorio base   : " (if base-dir base-dir "(nao definido)")))
  (princ (strcat "\nDLL carregada    : " (if dll-path dll-path "(nenhuma)")))
  (princ "\nComandos disponiveis:")
  (princ "\n  MCPCHAT   - Abre a paleta do chat de IA")
  (princ "\n  MCPSTATUS - Exibe o status da bridge e do servidor")
  (princ "\n  MCPLOAD   - Carrega ou tenta novamente carregar a DLL da bridge")
  (princ "\n  MCPHELP   - Exibe esta ajuda e o status atual\n")
  (princ)
)

(_zwcad-mcp-autoload nil)
(princ)
