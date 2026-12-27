"""Uses this computer the way A.T.L.A.S. does, and checks what happened. Runs against both apps.

usage: drive.py KEY        (Utter, or mac/test/computer/main.swift, must be running with that coach key)
"""
import ctypes, hashlib, hmac, http.client, http.server, json, socketserver, subprocess, sys, threading, time

KEY, SITE, MAC = sys.argv[1], 'https://aios2-cloud.vercel.app', sys.platform == 'darwin'
TOKEN = hmac.new(KEY.encode(), b'atlas-computer-v1', hashlib.sha256).hexdigest()
bad = 0


def raw(method='POST', body=None, **change):
    head = {'Host': '127.0.0.1:47600', 'Origin': SITE, 'X-Atlas-Key': TOKEN, 'Content-Type': 'application/json'}
    head.update({k.replace('_', '-'): v for k, v in change.items()})
    c = http.client.HTTPConnection('127.0.0.1', 47600, timeout=30)
    c.request(method, '/atlas', json.dumps(body or {}), head)
    r = c.getresponse()
    text = r.read()
    return r.status, json.loads(text) if text else None


def do(what, **more):
    t = time.time()
    r = raw(body={'do': what, **more})[1]
    print(f'     {what} {json.dumps(more)[:70]} -> {json.dumps(r)[:110]} ({time.time() - t:.2f}s)')
    return r


def ok(name, good, extra=''):
    global bad
    bad += not good
    print('ok  ' if good else 'FAIL', name, extra, flush=True)


def find(view, *roles, name=''):
    return next((x for x in view.get('items', []) if x['role'] in roles and name.lower() in x['name'].lower()), None)


def look(want, tries=8):
    """Looks until the window has what we want in it."""
    for _ in range(tries):
        v = do('see')
        if want(v):
            return v
        time.sleep(1)
    print(json.dumps(v)[:3000])
    return v


def human_esc():
    if MAC:
        subprocess.run(['osascript', '-e', 'tell application "System Events" to key code 53'], timeout=20)
    else:
        for up in (0, 2):
            ctypes.windll.user32.keybd_event(0x1B, 1, up, 0)
    time.sleep(.6)


def human_click(item):
    """A real click in the middle of something `see` found, the way his own mouse does it."""
    if MAC:
        out = subprocess.run(['osascript', '-e', 'tell application "System Events" to get {position, size} of front window of (first process whose frontmost is true)'], capture_output=True, text=True, timeout=20).stdout
        l, t, w, h = [int(n) for n in out.replace(' ', '').strip().split(',')]
        x, y = l + w * item['x'] / 100, t + h * item['y'] / 100
        subprocess.run(['osascript', '-l', 'JavaScript', '-e', f'''ObjC.import("CoreGraphics"); ObjC.import("Foundation");
            [1, 2].forEach(t => {{ $.CGEventPost(0, $.CGEventCreateMouseEvent($(), t, $.CGPointMake({x}, {y}), 0)); $.NSThread.sleepForTimeInterval(0.08) }})'''], timeout=20)
    else:
        u, box = ctypes.windll.user32, (ctypes.c_long * 4)()
        u.GetWindowRect(u.GetForegroundWindow(), box)
        u.SetCursorPos(int(box[0] + (box[2] - box[0]) * item['x'] / 100), int(box[1] + (box[3] - box[1]) * item['y'] / 100))
        time.sleep(.1)
        for what in (2, 4):
            u.mouse_event(what, 0, 0, 0, 0)
            time.sleep(.08)
    time.sleep(.7)


def click_at(x, y):
    if MAC:
        subprocess.run(['osascript', '-l', 'JavaScript', '-e', f'''ObjC.import("CoreGraphics"); ObjC.import("Foundation");
            [5, 1, 2].forEach(t => {{ $.CGEventPost(0, $.CGEventCreateMouseEvent($(), t, $.CGPointMake({x}, {y}), 0)); $.NSThread.sleepForTimeInterval(0.08) }})'''], timeout=20)
    else:
        u = ctypes.windll.user32
        u.SetCursorPos(int(x), int(y))
        time.sleep(.1)
        for what in (2, 4):
            u.mouse_event(what, 0, 0, 0, 0)
            time.sleep(.08)
    time.sleep(.5)


def card():
    """Where the yes/no card is on screen: left, top, width, height."""
    if MAC:
        out = subprocess.run(['osascript', '-l', 'JavaScript', '-e', '''ObjC.import("CoreGraphics"); ObjC.bindFunction("CFMakeCollectable", ["id", ["void *"]]);
            JSON.stringify(ObjC.deepUnwrap($.CFMakeCollectable($.CGWindowListCopyWindowInfo(1, 0))).map(w => w.kCGWindowBounds))'''], capture_output=True, text=True, timeout=20)
        try:
            return next(((b['X'], b['Y'], b['Width'], b['Height']) for b in json.loads(out.stdout) if (int(b['Width']), int(b['Height'])) == (400, 178)), None)
        except Exception as e:
            print('     no list of windows:', e, out.stderr[:300])
            return None
    found, u, all_ = [], ctypes.windll.user32, []

    def each(h, _):
        box, name = (ctypes.c_long * 4)(), ctypes.create_unicode_buffer(50)
        u.GetWindowRect(h, box)
        u.GetWindowTextW(h, name, 50)
        w, t = box[2] - box[0], box[3] - box[1]
        if name.value == 'Utter':
            all_.append((bool(u.IsWindowVisible(h)), hex(u.GetWindowLongW(h, -20) & 0xffffffff), *box))
        if u.IsWindowVisible(h) and name.value == 'Utter' and 1.9 < w / max(1, t) < 2.4 and 300 < w < 1300:
            found.append((box[0], box[1], w, t))
        return True
    u.EnumWindows(ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)(each), 0)
    print('     windows:', all_)
    return found[0] if found else None


def picture(name, after=0):
    """What the screen looks like while he works (Windows; film.py does this on the Mac)."""
    if MAC:
        return
    ps = f'Start-Sleep -Milliseconds {after}; Add-Type -AssemblyName System.Windows.Forms,System.Drawing; $b=[Windows.Forms.Screen]::PrimaryScreen.Bounds; $i=New-Object Drawing.Bitmap $b.Width,$b.Height; [Drawing.Graphics]::FromImage($i).CopyFromScreen(0,0,0,0,$i.Size); $i.Save((Join-Path (Get-Location) "{name}.png"))'
    return subprocess.Popen(['powershell', '-NoProfile', '-Command', ps])


def human_type(text):
    if MAC:
        subprocess.run(['osascript', '-e', f'tell application "System Events" to keystroke "{text}"'], timeout=20)
    else:
        u = ctypes.windll.user32
        for ch in text:
            k = u.VkKeyScanW(ord(ch))
            keys = ([0x10] if k >> 8 & 1 else []) + [k & 255]
            for up in (0, 2):
                for vk in keys if not up else keys[::-1]:
                    u.keybd_event(vk, 1, up, 0)
            time.sleep(.03)
    time.sleep(.5)


class Watching(threading.Thread):
    """Listens to what Utter says he does, like the page."""
    def __init__(self):
        super().__init__(daemon=True)
        self.lines, self.c = [], http.client.HTTPConnection('127.0.0.1', 47600, timeout=30)
        self.c.request('POST', '/atlas', '{"do":"watched"}', {'Host': '127.0.0.1:47600', 'Origin': SITE, 'X-Atlas-Key': TOKEN, 'Content-Type': 'application/json'})
        self.start()

    def run(self):
        try:
            r = self.c.getresponse()
            for line in iter(r.readline, b''):
                self.lines.append(json.loads(line))
        except Exception as e:
            print('     the line ended:', e)

    def did(self, what, **more):
        return next((x for x in self.lines if x.get('did') == what and all(str(v).lower() in str(x.get(k, '')).lower() for k, v in more.items())), None)

    def end(self):
        return next((x['end'] for x in self.lines if 'end' in x), None)

    def wait(self, test, seconds=6):
        for _ in range(int(seconds * 5)):
            if test():
                return True
            time.sleep(.2)
        return False


class Page(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200)
        self.send_header('Content-Type', 'text/html')
        self.end_headers()
        self.wfile.write(b'<title>Atlas test page</title><h1>Pool party</h1><button onclick="this.textContent=\'Clicked it\'">Press me</button>'
                         b'<p><label>Your name <input id=n></label><p><label>Secret <input type=password></label>')

    def log_message(self, *a):
        pass


for _ in range(40):
    try:
        raw()
        break
    except OSError:
        time.sleep(1)

ok('other websites are refused', raw(Origin='https://evil.example')[0] == 403)
ok('a fake address is refused', raw(Host='evil.example:47600')[0] == 403)
ok('a wrong key is refused', raw(X_Atlas_Key='0' * 64)[0] == 401)
ok('the browser may ask first', raw('OPTIONS')[0] == 204)
ok('nothing works while the switch is off', do('see')['ok'] is False)
on = do('on')
ok('switch on', on['ok'], on)
if not on['allowed']:
    print('Accessibility is not allowed on this machine: stopping here')
    sys.exit(bad)
ok('nothing works before a job starts', do('see')['ok'] is False)
do('begin', task='Write a note, then fill in a form')

ok('opens an app', do('open', app='TextEdit' if MAC else 'Notepad')['ok'])
time.sleep(1.5)
if MAC:
    do('keys', keys='cmd+n')
view = look(lambda v: find(v, 'text box', 'field'))
print('     window:', view.get('app'), '|', view.get('title'), '|', [(x['role'], x['name']) for x in view.get('items', [])][:14])
box = find(view, 'text box', 'field')
ok('finds where to type', box is not None)
if box:
    ok('clicks it', do('click', i=box['i'])['ok'])
    ok('types', do('type', text='Hello from ATLAS, caf\u00e9 \U0001F642\nsecond line')['ok'])
    value = (find(do('see'), 'text box', 'field') or {}).get('value', '')
    ok('the words are there', 'Hello from ATLAS, caf\u00e9' in value and 'second line' in value.lower(), value)   # macOS likes a capital there
    picture('screen-typing')
    t = time.time()
    do('type', text=' and this is typed slowly enough to watch')
    ok('types at a speed you can watch', .9 < time.time() - t < 5, f'{time.time() - t:.1f}s')
    t = time.time()
    do('type', text='and a long one goes faster ' * 40)
    ok('but a long text does not take forever', time.time() - t < 14, f'{time.time() - t:.1f}s')
    do('keys', keys='mod+a')
    do('type', text='Replaced')
    value = (find(do('see'), 'text box', 'field') or {}).get('value', '')
    ok('shortcuts work', value.strip() == 'Replaced', value)

    # Something else comes to the front, like the browser when you answer him.
    v = do('see')
    subprocess.Popen(['open', '-a', 'Calculator'] if MAC else ['mspaint'])
    time.sleep(5)
    do('type', text=' and back')
    value = (find(do('see'), 'text box', 'field') or {}).get('value', '')
    ok('goes back to the window he was in', 'and back' in value, value)

ok('terminals are off limits', do('open', app='Terminal' if MAC else 'PowerShell')['ok'] is False)
ok('so are odd links', do('open', url='file:///etc/hosts')['ok'] is False)
ok('says so when an app is missing', 'no app' in do('open', app='zzgarbage').get('error', ''))

threading.Thread(target=socketserver.ThreadingTCPServer(('127.0.0.1', 8123), Page).serve_forever, daemon=True).start()
do('open', url='http://127.0.0.1:8123/')   # served without HTTPServer, whose name lookup makes macOS ask about the local network
view = look(lambda v: find(v, 'button', name='press me'), 12)
b = find(view, 'button', name='press me')
ok('reads a web page', b is not None, view.get('title'))
if b:
    do('click', i=b['i'])
    ok('clicks a button on it', find(look(lambda v: find(v, 'button', name='clicked it'), 4), 'button', name='clicked it') is not None)
    n = find(do('see'), 'field', name='your name')
    if n:
        do('click', i=n['i'])
        do('type', text='Josh')
    ok('fills in a form', 'Josh' in json.dumps(find(do('see'), 'field', name='your name')))
    # The browser is in front now: he goes there the way you would, by typing the address.
    t = time.time()
    ok('goes to an address by typing it', do('open', url='http://127.0.0.1:8123/typed')['ok'] and time.time() - t > 2, f'{time.time() - t:.1f}s')
    v = look(lambda v: '/typed' in v.get('url', ''), 8)
    ok('and gets there', v.get('url', '').endswith('/typed'), v.get('url'))
    b = find(v, 'button', name='press me')
    if b:
        do('click', i=b['i'])
        t = time.time()
        n = find(v, 'field', name='your name')
        do('click', i=n['i'])
        ok('the mouse glides', .4 < time.time() - t < 3, f'{time.time() - t:.1f}s')

    # A yes on the screen
    def asked(**how):
        out = {}
        th = threading.Thread(target=lambda: out.update(do('ask', text='press \u201cPlace order\u201d in this browser')))
        th.start()
        time.sleep(1.2)
        return th, out
    for want in (True, False):
        th, out = asked()
        c = card()
        ok('the card is up', c is not None)
        if want:
            shot = picture('screen-card')
            shot and shot.wait(20)
        if c:
            click_at(c[0] + c[2] * (.27 if want else .73), c[1] + c[3] * .74)
        th.join(4)
        ok('yes means yes' if want else 'no means no', out.get('yes') is want, out)
        do('answered')
        th.join(5)
    th, out = asked()
    do('answered')
    th.join(5)
    ok('answered somewhere else: it goes away', out.get('ok') and 'yes' not in out and card() is None, out)
    ok('the window he was in is still in front', do('see').get('url', '').endswith('/typed'))
    p = find(do('see'), 'password box')
    ok('sees the password box, not what is in it', p is not None and p.get('value') == '(hidden)', p)
    if p:
        r = do('click', i=p['i'])
        if MAC:
            # Esc can't be seen while a password box has the keyboard, so the job has to end right there.
            time.sleep(.5)
            r = r if r.get('stopped') else do('see')
            ok('hands over at a password box', r.get('stopped') is True, r)
            ok('and will not start again on one', do('begin')['ok'] is False)
        ok('will not type a password', do('type', text='hunter2')['ok'] is False)
        if MAC:
            subprocess.run(['open', '-a', 'TextEdit'])
            time.sleep(2)
            ok('carries on once it is gone', do('begin')['ok'])

th = None
if view and b:
    out = {}
    th = threading.Thread(target=lambda: out.update(do('ask', text='press something')))
    th.start()
    time.sleep(1)
human_esc()
if th:
    th.join(5)
    ok('Esc also answers the card', out.get('stopped') is True, out)
r = do('see')
ok('Esc stops him', r['ok'] is False and r.get('stopped') is True)
ok('and he stays stopped', do('click', i=0).get('stopped') is True)
do('begin')
ok('until the next job', do('see')['ok'])
do('off')
ok('switch off', do('see')['ok'] is False)

# ---------- he does it himself, and A.T.L.A.S. watches
ok('no watching while the switch is off', do('watch')['ok'] is False)
do('on')
do('begin')
ok('switches to an app that is open', do('switch', app='TextEdit' if MAC else 'Notepad')['ok'])
ok('says so when it is not open', 'open' in do('switch', app='zzgarbage').get('error', ''))
if MAC:
    do('see')
    ok('chooses from the menu bar', do('menu', path=['Format', 'Make Rich Text'])['ok'] or do('menu', path=['Format', 'Make Plain Text'])['ok'])
    ok('says so when it is not in the menu', do('menu', path=['File', 'zzgarbage'])['ok'] is False)
do('open', url='http://127.0.0.1:8123/')
view = look(lambda v: find(v, 'field', name='your name'), 12)
ok('knows the address of a web page', view.get('url', '').startswith('http://127.0.0.1:8123'), view.get('url'))
name, press, box = find(view, 'field', name='your name'), find(view, 'button', name='press me'), find(view, 'password box')
do('end')
if name and press and box:
    ok('starts watching', do('watch')['ok'])
    w = Watching()
    ok('keeps the line open', w.wait(lambda: any(x.get('on') for x in w.lines)))
    human_click(name)
    human_type('Dana Reed')
    human_click(press)
    ok('sees which button', w.wait(lambda: w.did('click', kind='button', name='press me')), w.lines)
    ok('sees what was typed, and where', (w.did('type', name='your name') or {}).get('text') == 'Dana Reed', w.did('type'))
    ok('knows the app, the window and the page', all((w.did('click', name='press me') or {}).get(k) for k in ('app', 'title', 'url')), w.did('click'))
    ok('and what is next to it', bool((w.did('click', name='press me') or {}).get('near') or (w.did('click', name='press me') or {}).get('next')))
    human_click(box)
    human_type('hunter2')
    ok('says only that a password was typed', w.wait(lambda: w.did('secret')))
    if MAC:
        human_click(name)   # Esc can't be seen while the password box has the keyboard, and Safari's buttons don't take it
    human_esc()
    ok('Esc ends the watching', w.wait(lambda: w.end() == 'esc'), w.end())
    ok('the password is nowhere', 'hunter' not in json.dumps(w.lines) and not any('hunter2'.startswith(str(x.get('keys'))) and x.get('did') == 'keys' for x in w.lines), w.lines[-6:])
    ok('and it stays ended', do('begin')['ok'] and do('see')['ok'])
    do('end')
    do('watch')
    w = Watching()
    w.wait(lambda: w.lines)
    do('unwatch')
    ok('the page can end it', w.wait(lambda: w.end() == 'done'), w.end())
    do('watch')
    w = Watching()
    w.wait(lambda: w.lines)
    do('off')
    ok('the switch ends it too', w.wait(lambda: w.end() == 'off'), w.end())
    do('on')
    do('watch')
    time.sleep(12)
    w = Watching()
    ok('nobody listening ends it by itself', w.wait(lambda: w.end() == 'gone' or any('error' in x for x in w.lines)), w.lines)
do('off')
print(f'{bad} FAILED' if bad else 'all computer checks pass')
sys.exit(bad)
