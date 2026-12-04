"""
Builds Docs/VariLab_User_Guide.pdf from USER_GUIDE.md (the same source as the in-app guide):

    python tools/build_userguide_pdf.py

Markdown -> styled HTML (Python 'markdown' package) -> PDF with Microsoft Edge (or Chrome) in
headless mode. Section links in the Table of Contents and the References' web links stay
clickable in the PDF. Run it after editing USER_GUIDE.md, together with build_userguide_view.py.
"""
import pathlib, re, subprocess, sys, tempfile, shutil
import markdown

ROOT = pathlib.Path(__file__).resolve().parent.parent
MD = ROOT / "USER_GUIDE.md"
OUT = ROOT / "Docs" / "VariLab_User_Guide.pdf"
BROWSERS = [r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            r"C:\Program Files\Google\Chrome\Application\chrome.exe"]


def version():
    m = re.search(r'Version\s*=\s*"([\d.]+)"', (ROOT / "AppVersion.cs").read_text(encoding="utf-8-sig")) \
        if (ROOT / "AppVersion.cs").exists() else None
    if m: return m.group(1)
    for p in ROOT.rglob("AppVersion*.cs"):
        m = re.search(r'"(\d+\.\d+\.\d+)"', p.read_text(encoding="utf-8-sig"))
        if m: return m.group(1)
    return ""


def slug(value, separator="-"):
    # GitHub-style anchors, so the guide's own [text](#anchor) links resolve
    s = value.strip().lower()
    s = re.sub(r"[^\w\- ]", "", s)
    return s.replace(" ", separator)


CSS = """
@page { size: Letter; margin: 0.75in 0.7in; }
body { font-family: Arial, Helvetica, sans-serif; font-size: 10pt; line-height: 1.4; color: #1d2330; }
h1 { font-size: 22pt; color: #2e3440; border-bottom: 3px solid #5e81ac; padding-bottom: 4pt; margin-top: 0; }
h2 { font-size: 15pt; color: #2e3440; border-bottom: 1px solid #c8ced8; padding-bottom: 2pt; margin-top: 18pt;
     break-after: avoid; }
h2:not(:first-of-type) { break-before: page; }
h3 { font-size: 12pt; color: #3b4252; margin-top: 12pt; break-after: avoid; }
h4 { font-size: 10.5pt; color: #3b4252; break-after: avoid; }
p, li { orphans: 3; widows: 3; }
a { color: #3a5f8f; text-decoration: none; }
code { font-family: Consolas, monospace; font-size: 9pt; background: #eef1f5; padding: 0 2px; border-radius: 2px; }
pre { background: #eef1f5; padding: 6pt 8pt; border-radius: 3px; font-size: 8.5pt; white-space: pre-wrap; }
pre code { background: none; padding: 0; }
table { border-collapse: collapse; margin: 6pt 0; font-size: 9pt; width: 100%; break-inside: auto; }
th { background: #e5e9f0; text-align: left; }
th, td { border: 1px solid #c8ced8; padding: 3pt 5pt; vertical-align: top; }
tr { break-inside: avoid; }
blockquote { margin: 6pt 0; padding: 4pt 10pt; border-left: 3px solid #88c0d0; background: #f3f6f9; color: #33394a; }
img { max-width: 100%; display: block; margin: 6pt 0 2pt 0; break-inside: avoid; }
hr { border: none; border-top: 1px solid #d8dee9; margin: 10pt 0; }
.cover { text-align: center; margin-top: 2.2in; break-after: page; }
.cover .title { font-size: 34pt; font-weight: bold; color: #2e3440; }
.cover .sub { font-size: 14pt; color: #4c566a; margin-top: 10pt; }
.cover .meta { margin: 2.4in auto 0 auto; width: 5.2in; font-size: 11pt; color: #33394a; line-height: 1.6; }
.cover .meta .small { font-size: 9pt; color: #4c566a; margin-top: 6pt; line-height: 1.4; }
"""


def main():
    md_text = MD.read_text(encoding="utf-8-sig")
    ver = version()
    # The Markdown's own H1 becomes the cover page; drop it from the body.
    md_text = re.sub(r"^# .*\n", "", md_text, count=1)
    # Figures: the page is printed from a temp folder, so point local images at their real files.
    md_text = re.sub(r"!\[([^\]]*)\]\((?!https?:)([^)\s]+)\)",
                     lambda m: f"![{m.group(1)}]({(ROOT / m.group(2)).resolve().as_uri()})", md_text)
    # GitHub nests list items indented 2–3 spaces; Python-Markdown needs 4 per level.
    def renest(m):
        n = len(m.group(1))
        return " " * (4 * (1 if n <= 3 else 2 if n <= 6 else 3)) + m.group(2)
    md_text = re.sub(r"^( {2,9})((?:[-*+]|\d+\.) )", renest, md_text, flags=re.M)
    # GitHub starts a list right under a paragraph line; Python-Markdown needs a blank line first.
    item = re.compile(r"^(?:[-*+]|\d+\.) ")
    out = []
    for ln in md_text.split("\n"):
        prev = out[-1] if out else ""
        if item.match(ln) and prev.strip() and not item.match(prev) and not prev.startswith((" ", "\t", "|", ">")):
            out.append("")
        out.append(ln)
    md_text = "\n".join(out)
    body = markdown.markdown(md_text, extensions=["tables", "fenced_code", "toc", "sane_lists"],
                             extension_configs={"toc": {"slugify": slug}})
    cover = (f'<div class="cover"><div class="title">VariLab User Guide</div>'
             f'<div class="sub">Version {ver}</div>'
             f'<div class="sub" style="font-size:10pt">Variable-star photometry and period analysis</div>'
             f'<div class="meta"><div><b>Author:</b> Art Trail</div>'
             f'<div><b>License:</b> MIT License — Copyright © 2026 Art Trail</div>'
             f'<div class="small">Free to use, copy, modify and distribute, provided the copyright and license notice are kept. '
             f'Provided “as is”, without warranty of any kind. Full text: the LICENSE file installed with VariLab, or '
             f'<a href="https://github.com/ArtTrail/VariLab/blob/main/LICENSE">github.com/ArtTrail/VariLab/blob/main/LICENSE</a>.</div>'
             f'<div class="small">Comparison-star selection uses the Stone method (Geoff Stone).</div></div></div>')
    html = f'<!doctype html><html><head><meta charset="utf-8"><title>VariLab User Guide {ver}</title><style>{CSS}</style></head><body>{cover}{body}</body></html>'

    browser = next((b for b in BROWSERS if pathlib.Path(b).exists()), None)
    if browser is None:
        sys.exit("No Edge or Chrome found to print the PDF.")
    OUT.parent.mkdir(parents=True, exist_ok=True)
    tmp = pathlib.Path(tempfile.mkdtemp(prefix="vl_guide_"))
    try:
        page = tmp / "guide.html"
        page.write_text(html, encoding="utf-8")
        pdf = tmp / "guide.pdf"
        # Separate throw-away profile so the user's own browser session is never touched.
        subprocess.run([browser, "--headless=new", "--disable-gpu", "--no-pdf-header-footer",
                        f"--user-data-dir={tmp / 'profile'}", f"--print-to-pdf={pdf}", page.as_uri()],
                       check=True, timeout=180, capture_output=True)
        if not pdf.exists() or pdf.stat().st_size < 10000:
            sys.exit("PDF was not produced.")
        shutil.copyfile(pdf, OUT)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    print(f"wrote {OUT.relative_to(ROOT)} ({OUT.stat().st_size / 1024:.0f} KB, version {ver})")


if __name__ == "__main__":
    main()
