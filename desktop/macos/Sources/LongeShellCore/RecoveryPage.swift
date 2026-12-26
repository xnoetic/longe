import Foundation

/// T-68 / R-57 (docs/desktop-app-plan.md §2.7): Offline recovery HTML rendered when longe-host
/// fails before handoff. Follows DESIGN.md Light (宣纸清琉) and Dark (月夜青墨) tokens with
/// zero external requests and zero credentials/paths exposed in the page body.
public enum RecoveryPage {
    public static func escapeHTML(_ text: String) -> String {
        text
            .replacingOccurrences(of: "&", with: "&amp;")
            .replacingOccurrences(of: "<", with: "&lt;")
            .replacingOccurrences(of: ">", with: "&gt;")
            .replacingOccurrences(of: "\"", with: "&quot;")
            .replacingOccurrences(of: "'", with: "&#39;")
    }

    public static func render(diagnostic: StartupDiagnostic, theme: BootTheme, systemIsDark: Bool) -> String {
        let isDark = theme.resolvedIsDark(systemIsDark: systemIsDark)
        let code = escapeHTML(diagnostic.code)
        let summary = escapeHTML(diagnostic.summary)
        let title = diagnostic.code == "PROFILE_TOO_NEW" ? "本机档案需要新版 Longe" : "暂时无法启动 Longe 服务"
        let hint = diagnostic.readOnly
            ? "原有数据目录未被修改。你可以重试、在访达中查看数据目录，或导出不含隐私信息的公开四列诊断。"
            : "可以重试启动、查看数据目录，或导出公开四列诊断；也可以前往版本存档获取上一版本。"

        return """
        <!doctype html>
        <html lang="zh-CN" data-theme="\(isDark ? "dark" : "light")">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>\(title) · Longe</title>
        <style>
        :root {
          --font-sans: -apple-system,BlinkMacSystemFont,"PingFang SC","Hiragino Sans GB",system-ui,sans-serif;
          --font-mono: ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;
          --paper: #faf8f5; --card: #ffffff; --ink: #1a1813; --muted: #5b5852;
          --line: #dfdcd7; --soft: #eeebe7; --accent: #a22626; --accent-hover: #821c1c;
          --on-accent: #ffffff; --control: #8f8c85;
          color-scheme: light;
        }
        :root[data-theme="dark"] {
          --paper: #0a0f13; --card: #171e23; --ink: #e5eaee; --muted: #aeb5bb;
          --line: #282f34; --soft: #222a30; --accent: #f38d84; --accent-hover: #f7a49c;
          --on-accent: #1a1010; --control: #737c82;
          color-scheme: dark;
        }
        * { box-sizing: border-box; }
        body {
          margin: 0; min-height: 100vh; display: flex; align-items: center; justify-content: center;
          padding: 24px; background: var(--paper); color: var(--ink); font-family: var(--font-sans);
          font-size: 14px; line-height: 1.55;
        }
        main {
          width: min(560px, 100%); background: var(--card); border: 1px solid var(--line);
          border-radius: 12px; padding: 28px;
        }
        h1 { margin: 0 0 8px; font-size: 18px; font-weight: 600; line-height: 1.35; }
        p { margin: 0 0 16px; color: var(--muted); }
        dl {
          margin: 0 0 20px; padding: 12px 16px; border-radius: 8px; background: var(--soft);
          display: grid; grid-template-columns: auto 1fr; gap: 8px 16px; font-size: 13px;
        }
        dt { color: var(--muted); font-weight: 500; }
        dd { margin: 0; font-family: var(--font-mono); overflow-wrap: anywhere; font-variant-numeric: tabular-nums; }
        .actions { display: flex; flex-wrap: wrap; gap: 8px; }
        button {
          min-height: 40px; padding: 0 16px; border-radius: 8px; border: 1px solid var(--line);
          background: var(--card); color: var(--ink); font: inherit; font-weight: 500; cursor: pointer;
        }
        button:hover { background: var(--soft); border-color: var(--control); }
        button.primary { background: var(--ink); color: var(--paper); border-color: transparent; }
        button.primary:hover { opacity: 0.9; }
        button:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
        </style>
        </head>
        <body>
        <main role="alert">
          <h1>\(title)</h1>
          <p>\(hint)</p>
          <dl>
            <dt>错误码</dt><dd>\(code)</dd>
            <dt>摘要</dt><dd>\(summary)</dd>
          </dl>
          <div class="actions">
            <button type="button" class="primary" onclick="location.href='longe-recovery://retry'">重试启动</button>
            <button type="button" onclick="location.href='longe-recovery://reveal-data'">在访达中显示数据目录</button>
            <button type="button" onclick="location.href='longe-recovery://export-diagnostics'">导出诊断</button>
            <button type="button" onclick="location.href='\(ShellConstants.archiveURLString)'">前往版本存档</button>
          </div>
        </main>
        </body>
        </html>
        """
    }
}
