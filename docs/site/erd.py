# Draws the logical ERD of the Solution Design into design.src.html between <!--ERD--> and <!--/ERD-->.
# Tables and relationships read from BankMicroServiceSolution/db/V1__withdrawal_schema.sql and
# db/local/V0__local_accounts_and_seed.sql (not from memory). Then: python erd.py
import pathlib, re
H, R = 26, 18  # header height, row height
K = {'pk': 'PK', 'fk': 'FK', 'uq': 'UQ', 'c': ''}
boxes, out, lines = {}, [], []

def box(key, title, x, y, w, rows, kind):
    h = H + R * len(rows)
    boxes[key] = (x, y, w, h)
    out.append(f'<g class="erd erd-{kind}"><rect class="erd-box" x="{x}" y="{y}" width="{w}" height="{h}" rx="4"/>'
               f'<path class="erd-head" d="M{x},{y+H} V{y+4} Q{x},{y} {x+4},{y} H{x+w-4} Q{x+w},{y} {x+w},{y+4} V{y+H} Z"/>'
               f'<text class="erd-t" x="{x+10}" y="{y+17}">{title}</text>')
    for i, (k, col) in enumerate(rows):
        cy = y + H + R * i + 13
        if i: out.append(f'<line class="erd-sep" x1="{x}" y1="{y+H+R*i}" x2="{x+w}" y2="{y+H+R*i}"/>')
        out.append(f'<text class="erd-k" x="{x+10}" y="{cy}">{K[k]}</text><text class="erd-c{" erd-pk" if k=="pk" else ""}" x="{x+36}" y="{cy}">{col}</text>')
    out.append('</g>')

def rowy(key, i):
    x, y, w, h = boxes[key]; return y + H + R * i + 9

def rel(points, kind, opt=False):
    """points run parent -> child. kind: cascade | restrict | link. opt: parent end is zero-or-one."""
    d = 'M' + ' L'.join(f'{x},{y}' for x, y in points)
    lines.append(f'<path class="erd-l erd-{kind}" d="{d}"/>')
    (x0, y0), (x1, y1) = points[0], points[1]
    ux, uy = (x1 > x0) - (x1 < x0), (y1 > y0) - (y1 < y0); px, py = -uy, ux
    for dist in ([8] if opt else [8, 13]):
        bx, by = x0 + ux * dist, y0 + uy * dist
        lines.append(f'<line class="erd-m erd-{kind}" x1="{bx+px*6}" y1="{by+py*6}" x2="{bx-px*6}" y2="{by-py*6}"/>')
    if opt: lines.append(f'<circle class="erd-o erd-{kind}" cx="{x0+ux*17}" cy="{y0+uy*17}" r="4"/>')
    (x0, y0), (x1, y1) = points[-1], points[-2]
    ux, uy = (x1 > x0) - (x1 < x0), (y1 > y0) - (y1 < y0); px, py = -uy, ux
    fx, fy = x0 + ux * 12, y0 + uy * 12
    for s in (-7, 0, 7):
        lines.append(f'<line class="erd-m erd-{kind}" x1="{fx}" y1="{fy}" x2="{x0+px*s}" y2="{y0+py*s}"/>')
    lines.append(f'<circle class="erd-o erd-{kind}" cx="{x0+ux*18}" cy="{y0+uy*18}" r="4"/>')

# accounts: pre-existing table; V1 adds status and the non-negative check
box('acc', 'accounts', 30, 40, 220, [('pk', 'id  BIGINT'), ('c', 'balance  DECIMAL(19,2)'), ('c', 'status  VARCHAR(20)')], 'people')
# withdrawals: one row per attempt (audit, idempotency store, daily-limit source)
box('wd', 'withdrawals', 350, 40, 280, [('pk', 'id  UNIQUEIDENTIFIER'), ('uq', 'idempotency_key  VARCHAR(64)'),
    ('fk', 'account_id  BIGINT  NOT NULL'), ('c', 'amount  DECIMAL(19,2)'), ('c', 'status  COMPLETED|REJECTED'),
    ('c', 'rejection_reason  VARCHAR(40)'), ('c', 'balance_after  DECIMAL(19,2)'), ('c', 'created_at  DATETIME2 (UTC)')], 'strong')
# outbox: events waiting for SNS
box('ob', 'outbox', 700, 40, 240, [('pk', 'id  BIGINT IDENTITY'), ('uq', 'event_id  UNIQUEIDENTIFIER'),
    ('c', 'event_type  VARCHAR(100)'), ('c', 'aggregate_id  VARCHAR(64)'), ('c', 'payload  NVARCHAR(MAX)'),
    ('c', 'published_at  DATETIME2 NULL'), ('c', 'attempts  INT'), ('c', 'last_error  NVARCHAR(1000)')], 'flow')

# fk_withdrawals_account: REFERENCES accounts(id), no ON DELETE clause = NO ACTION (delete refused)
rel([(250, rowy('acc', 0)), (300, rowy('acc', 0)), (300, rowy('wd', 2)), (350, rowy('wd', 2))], 'restrict')
# logical only: aggregate_id holds the account id as text; no constraint
acc_bottom = boxes['acc'][1] + boxes['acc'][3]
rel([(140, acc_bottom), (140, 250), (675, 250), (675, rowy('ob', 3)), (700, rowy('ob', 3))], 'link')

svg = ('<svg viewBox="0 0 960 270" role="img" aria-label="Logical model: each withdrawal belongs to exactly one account and an '
       'account has zero or many withdrawals, with account deletion refused; outbox rows name the account in aggregate_id '
       'without a constraint.">' + ''.join(lines) + ''.join(out) + '</svg>')
p = pathlib.Path(__file__).with_name('design.src.html')
t = p.read_text(encoding='utf8')
t = re.sub(r'<!--ERD-->.*?<!--/ERD-->', lambda m: '<!--ERD-->' + svg + '<!--/ERD-->', t, flags=re.S)
p.write_text(t, encoding='utf8')
print('ERD written')
