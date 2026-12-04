"""
Builds Views/UserGuideView.axaml (Help -> User Guide) from USER_GUIDE.md, so the in-app guide
and the Markdown guide can never drift apart. Run after editing USER_GUIDE.md:

    python tools/build_userguide_view.py

Markdown handled: headings (##, ###, ####), paragraphs, bullet / numbered lists (nested by
indent), pipe tables (one text block per row), fenced code blocks, block quotes, horizontal
rules, **bold** / *italic* / `code` (shown as plain text, so the guide's search still works),
and links: [text](#anchor) -> text; [text](https://...) -> text, plus a clickable link under the
block. The Table of Contents is generated from the numbered sections, appendices and References.
"""
import re
from pathlib import Path
from xml.sax.saxutils import escape

ROOT = Path(__file__).resolve().parent.parent
MD = ROOT / "USER_GUIDE.md"
OUT = ROOT / "Views" / "UserGuideView.axaml"


def esc(s: str) -> str:
    return escape(s, {'"': "&quot;"})


LINK = re.compile(r"\[([^\]]+)\]\(([^)\s]+)\)")


def inline(text: str):
    """Markdown inline -> (plain text, [(label, url)] external links)."""
    links = []

    def repl(m):
        label, target = m.group(1), m.group(2)
        if target.startswith("http"):
            links.append((label, target))
        return label

    t = LINK.sub(repl, text)
    t = re.sub(r"\*\*(.+?)\*\*", r"\1", t)
    t = re.sub(r"(?<![\w*])\*(?!\s)(.+?)(?<!\s)\*(?![\w*])", r"\1", t)
    t = t.replace("`", "")
    return t.strip(), links


def section_key(heading: str):
    m = re.match(r"(\d+)\.", heading)
    if m: return "S" + m.group(1)
    m = re.match(r"Appendix ([A-Z])", heading)
    if m: return "App" + m.group(1)
    if heading.strip() == "References": return "Refs"
    return None


def main():
    lines = MD.read_text(encoding="utf-8-sig").replace("\r\n", "\n").split("\n")
    out = []          # XAML lines for the content panel
    toc = []          # (key, heading text)
    ind = " " * 12

    def text_block(text, links=(), margin="0,0,0,4", extra=""):
        plain, found = inline(text)
        if not plain: return
        out.append(f'{ind}<SelectableTextBlock TextWrapping="Wrap" Margin="{margin}"{extra} Text="{esc(plain)}"/>')
        all_links = list(links) + found
        if all_links:
            m = re.match(r"(\d+),", margin)
            left = m.group(1) if m else "0"
            out.append(f'{ind}<WrapPanel Margin="{left},0,0,6">')
            for label, url in all_links:
                out.append(f'{ind}    <HyperlinkButton Content="{esc(label)}" NavigateUri="{esc(url)}" Padding="0,0,14,0" ToolTip.Tip="{esc(url)}"/>')
            out.append(f"{ind}</WrapPanel>")

    i = 0
    # Skip the title and the Markdown TOC (regenerated below); keep the intro paragraphs.
    intro, para = [], []
    while i < len(lines) and not lines[i].startswith("## Table of Contents"):
        ln = lines[i]
        if ln.startswith("# ") or ln.strip() == "---":
            pass
        elif ln.strip() == "":
            if para: intro.append(" ".join(para)); para = []
        else:
            para.append(ln.strip())
        i += 1
    if para: intro.append(" ".join(para))
    while i < len(lines) and not re.match(r"## 1\. ", lines[i]):
        i += 1

    body = lines[i:]
    j = 0
    para = []
    first_h2 = True

    def flush_para():
        nonlocal para
        if para:
            text_block(" ".join(para))
            para = []

    while j < len(body):
        ln = body[j]
        s = ln.strip()
        if s.startswith("```"):
            flush_para()
            code = []
            j += 1
            while j < len(body) and not body[j].strip().startswith("```"):
                code.append(body[j]); j += 1
            j += 1
            out.append(f'{ind}<SelectableTextBlock FontFamily="Consolas,Courier New,monospace" TextWrapping="Wrap" Margin="24,2,0,6" Text="{esc(chr(10).join(code).strip())}"/>')
            continue
        m = re.match(r"^(#{2,4}) (.+)$", ln)
        if m:
            flush_para()
            level, head = len(m.group(1)), m.group(2).strip()
            if level == 2:
                if not first_h2:
                    out.append(f'{ind}<HyperlinkButton Content="↑ Back to top" Click="OnBackToTopClick" Padding="0" Margin="0,4,0,0" HorizontalAlignment="Left"/>')
                first_h2 = False
                key = section_key(head)
                name = f' x:Name="Section{key}"' if key else ""
                if key: toc.append((key, head))
                out.append(f'{ind}<TextBlock{name} Classes="h2" TextWrapping="Wrap" Margin="0,16,0,4" Text="{esc(inline(head)[0])}"/>')
            else:
                size = "16" if level == 3 else "15"
                out.append(f'{ind}<TextBlock FontWeight="SemiBold" FontSize="{size}" TextWrapping="Wrap" Margin="0,10,0,2" Text="{esc(inline(head)[0])}"/>')
            j += 1
            continue
        if s == "---":
            flush_para(); j += 1; continue
        if s.startswith("|"):
            flush_para()
            rows = []
            while j < len(body) and body[j].strip().startswith("|"):
                rows.append(body[j].strip()); j += 1
            cells = [[c.strip() for c in r.strip("|").split("|")] for r in rows]
            header = cells[0]
            data = [c for c in cells[1:] if not all(re.fullmatch(r":?-+:?", x) for x in c)]
            for r in data:
                if len(header) == 2:
                    text = f"{r[0]} — {r[1] if len(r) > 1 else ''}"
                else:
                    text = "   ".join(f"{h}: {v}" for h, v in zip(header, r))
                text_block("• " + text, margin="12,0,0,4")
            continue
        if s.startswith(">"):
            flush_para()
            q = []
            while j < len(body) and body[j].strip().startswith(">"):
                q.append(body[j].strip().lstrip(">").strip()); j += 1
            text_block(" ".join(q), margin="16,2,0,6", extra=' Classes="hint"')
            continue
        lm = re.match(r"^(\s*)([-*]|\d+\.)\s+(.*)$", ln)
        if lm:
            flush_para()
            depth = len(lm.group(1).replace("\t", "    ")) // 2
            marker = "•" if lm.group(2) in "-*" else lm.group(2)
            item = [lm.group(3)]
            base = len(lm.group(1))
            j += 1
            while j < len(body):
                nxt = body[j]
                if not nxt.strip(): break
                if re.match(r"^\s*([-*]|\d+\.)\s+", nxt) or re.match(r"^#{2,4} ", nxt) or nxt.strip().startswith(("|", "```", ">")):
                    break
                if len(nxt) - len(nxt.lstrip()) <= base and not nxt.startswith(" "):
                    break
                item.append(nxt.strip()); j += 1
            text_block(f"{marker} " + " ".join(item), margin=f"{12 + 18 * depth},0,0,3")
            continue
        im = re.match(r"^!\[([^\]]*)\]\(([^)\s]+)\)$", s)
        if im:
            # a figure on its own line; the PNG is an AvaloniaResource (Docs\images\** in the csproj)
            flush_para()
            src = im.group(2).replace("\\", "/")
            out.append(f'{ind}<Border Background="#FCFCFB" CornerRadius="4" Padding="6" Margin="0,6,0,4" HorizontalAlignment="Left" MaxWidth="960">')
            out.append(f'{ind}    <Image Source="avares://VariLab/{esc(src)}" Stretch="Uniform" ToolTip.Tip="{esc(im.group(1))}"/>')
            out.append(f'{ind}</Border>')
            j += 1
            continue
        if not s:
            flush_para(); j += 1; continue
        para.append(s)
        j += 1
    flush_para()
    out.append(f'{ind}<HyperlinkButton Content="↑ Back to top" Click="OnBackToTopClick" Padding="0" Margin="0,8,0,0" HorizontalAlignment="Left"/>')

    toc_xaml = []
    in_appendix = False
    for key, head in toc:
        if key.startswith("App") and not in_appendix:
            toc_xaml.append(f'{ind}    <TextBlock Text="Appendices" FontWeight="SemiBold" Margin="0,6,0,0"/>')
            in_appendix = True
        pad = "12,0,0,0" if key.startswith("App") else "0"
        toc_xaml.append(f'{ind}    <HyperlinkButton Content="{esc(inline(head)[0])}" Click="OnTocClick" Tag="{key}" Padding="0" Margin="{pad}" HorizontalAlignment="Left"/>')

    intro_xaml = [f'{ind}<SelectableTextBlock TextWrapping="Wrap" Margin="0,0,0,4" Text="{esc(inline(p)[0])}"/>' for p in intro]

    xaml = f'''<UserControl xmlns="https://github.com/avaloniaui"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             x:Class="VariLab.Views.UserGuideView">

    <!-- GENERATED from USER_GUIDE.md by tools/build_userguide_view.py — edit the Markdown and
         re-run the script rather than editing this file by hand. -->
    <Grid>
        <DockPanel>

            <!-- Fixed header: title + search stay in view while the guide scrolls beneath them. -->
            <StackPanel DockPanel.Dock="Top" Margin="32,20,32,0">

                <TextBlock Classes="title" Text="VariLab User Guide" Margin="0,0,0,4"/>

                <Border Background="{{StaticResource BrushBg2}}"
                        CornerRadius="4"
                        Padding="10,8"
                        Margin="0,8,0,0">
                    <DockPanel>
                        <TextBlock x:Name="SearchStatus"
                                   DockPanel.Dock="Right"
                                   VerticalAlignment="Center"
                                   Classes="hint"
                                   Margin="10,0,0,0"/>
                        <Button DockPanel.Dock="Right" Content="Clear"
                                Click="SearchClear_Click"
                                Padding="12,4" Margin="6,0,0,0"/>
                        <Button DockPanel.Dock="Right" Content="Find Next"
                                Click="FindNext_Click"
                                Padding="12,4" Margin="6,0,0,0"/>
                        <TextBox x:Name="SearchBox"
                                 Watermark="Search guide…"
                                 KeyDown="SearchBox_KeyDown"/>
                    </DockPanel>
                </Border>

            </StackPanel>

        <ScrollViewer x:Name="MainScrollViewer"
                      HorizontalScrollBarVisibility="Disabled"
                      VerticalScrollBarVisibility="Auto"
                      Padding="0,0,0,4">

        <StackPanel x:Name="ContentPanel" Spacing="2" Margin="32,12,32,24">
{chr(10).join(intro_xaml)}

            <TextBlock Classes="h2" Text="Table of Contents" Margin="0,12,0,4"/>
            <StackPanel Margin="0,0,0,12" Spacing="0">
{chr(10).join(toc_xaml)}
            </StackPanel>

{chr(10).join(out)}

            <Border Height="60"/>
        </StackPanel>
        </ScrollViewer>
        </DockPanel>
    </Grid>
</UserControl>
'''
    OUT.write_text(xaml, encoding="utf-8")
    print(f"wrote {OUT.name}: {len(out)} content lines, {len(toc)} TOC entries")


if __name__ == "__main__":
    main()
