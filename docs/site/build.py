# Builds the document pair from architecture.src.html, design.src.html and shared.css.
#
#   python build.py <architecture link> <design link>      neutral pages, e.g. to publish as artifacts
#   python build.py --brand brand.json                       a client-branded edition, local files only
#
# brand.json: { "logo": "path/to/logo.svg", "logoFill": "#0075C9", "accent": "#0075C9", "accentBg": "#E3F0FA",
#               "accentDark": "#5AAEE8", "accentDarkBg": "#10283D", "line": "Prepared for <Client> · <author>",
#               "out": "branded" }
# The logo's logoFill colour is swapped for currentColor so it follows the accent in both themes.
# The sources hold placeholders /*SHARED*/ (stylesheet), <!--BRAND--> (logo bar), ARCH_URL and DESIGN_URL (cross-links).
import json, sys, pathlib

d = pathlib.Path(__file__).parent
css = (d / 'shared.css').read_text(encoding='utf8')
args = sys.argv[1:]
brand = None
if '--brand' in args:
    i = args.index('--brand')
    brand = json.loads(pathlib.Path(args[i + 1]).read_text(encoding='utf8'))
    args = args[:i] + args[i + 2:]

extra_css, bar, out_dir = '', '', d
links = {'ARCH_URL': args[0] if args else 'ARCH_URL', 'DESIGN_URL': args[1] if len(args) > 1 else 'DESIGN_URL'}
if brand:
    a = brand['accent']
    ab, ad, adb = brand.get('accentBg', '#E3F0FA'), brand.get('accentDark', a), brand.get('accentDarkBg', '#10283D')
    extra_css = f"""
:root {{ --core: {a}; --core-bg: {ab}; }}
@media (prefers-color-scheme: dark) {{ :root:not([data-theme="light"]) {{ --core: {ad}; --core-bg: {adb}; }} }}
:root[data-theme="dark"] {{ --core: {ad}; --core-bg: {adb}; }}
@media print {{ html:root:not([data-theme="print-light"]) {{ --core: {a}; --core-bg: {ab}; }} }}
.brand {{ display: flex; align-items: center; justify-content: space-between; gap: 16px; flex-wrap: wrap; padding-bottom: 14px; margin-bottom: 8px; border-bottom: 1px solid var(--line); }}
.brand svg {{ height: 30px; width: auto; color: var(--core); }}
.brand span {{ font: 500 12px/1.4 var(--mono); color: var(--muted); letter-spacing: 0.04em; }}
"""
    lp = pathlib.Path(brand['logo'])
    if lp.suffix.lower() == '.png':
        # A raster logo (the client publishes no SVG): embed it as a data URI on a white plate,
        # so the client's own colours stay legible in dark mode too.
        import base64
        extra_css += ".brand img { height: 30px; width: auto; background: #fff; padding: 5px 9px; border-radius: 4px; box-sizing: content-box; }\n"
        logo = (f'<img src="data:image/png;base64,{base64.b64encode(lp.read_bytes()).decode()}" '
                f'alt="{brand.get("alt", "logo")}">')
    else:
        logo = lp.read_text(encoding='utf8')
        if brand.get('logoFill'):
            logo = logo.replace(f'fill="{brand["logoFill"]}"', 'fill="currentColor"')
        logo = logo.replace('<svg ', '<svg role="img" aria-label="logo" ', 1)
    bar = f'<div class="brand">{logo}<span>{brand.get("line", "")}</span></div>'
    links = {'ARCH_URL': 'architecture.html', 'DESIGN_URL': 'design.html'}
    out_dir = d / brand.get('out', 'branded')
    out_dir.mkdir(exist_ok=True)

for src, out in [('architecture.src.html', 'architecture.html'), ('design.src.html', 'design.html')]:
    if not (d / src).exists(): continue  # a pack may have the design document only
    t = (d / src).read_text(encoding='utf8').replace('/*SHARED*/', css + extra_css).replace('<!--BRAND-->', bar)
    for k, v in links.items():
        t = t.replace(f'https://claude.ai/artifact/{k}', v) if brand else t.replace(k, v)
    # Artifact publishing adds its own skeleton; local files need one to open and print on their own.
    page = t if not brand else '<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"></head><body style="margin:0">' + t + '</body></html>'
    (out_dir / out).write_text(page, encoding='utf8')
    if not brand:  # a standalone copy for screenshots and PDF printing
        (out_dir / ('preview-' + out)).write_text('<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"></head><body style="margin:0">' + t + '</body></html>', encoding='utf8')
print('built', out_dir)
