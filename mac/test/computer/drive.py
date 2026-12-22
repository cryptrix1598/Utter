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
do('begin')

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
    ok('the words are there', 'Hello from ATLAS, caf\u00e9' in value and 'second line' in value, value)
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

human_esc()
r = do('see')
ok('Esc stops him', r['ok'] is False and r.get('stopped') is True)
ok('and he stays stopped', do('click', i=0).get('stopped') is True)
do('begin')
ok('until the next job', do('see')['ok'])
do('off')
ok('switch off', do('see')['ok'] is False)
print(f'{bad} FAILED' if bad else 'all computer checks pass')
sys.exit(bad)
