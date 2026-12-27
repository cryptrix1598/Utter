"""Films A.T.L.A.S. using a real website, to see what it looks like. Nothing is ever submitted.

usage: film.py KEY        (mac/test/computer/main.swift must be running with that coach key)
"""
import hashlib, hmac, http.client, json, subprocess, sys, threading, time

TOKEN = hmac.new(sys.argv[1].encode(), b'atlas-computer-v1', hashlib.sha256).hexdigest()


def do(what, **more):
    c = http.client.HTTPConnection('127.0.0.1', 47600, timeout=60)
    c.request('POST', '/atlas', json.dumps({'do': what, **more}), {'Host': '127.0.0.1:47600', 'Origin': 'https://aios2-cloud.vercel.app', 'X-Atlas-Key': TOKEN, 'Content-Type': 'application/json'})
    r = json.loads(c.getresponse().read())
    print(what, json.dumps(more)[:80], '->', json.dumps(r)[:120], flush=True)
    return r


def find(name, *roles):
    for _ in range(5):
        for x in do('see').get('items', []):
            if name.lower() in x['name'].lower() and (not roles or x['role'] in roles):
                return x
        time.sleep(.6)


def click(name, *roles):
    x = find(name, *roles)
    if x:
        do('click', i=x['i'])
    return x


for _ in range(20):
    try:
        do('on')
        break
    except OSError:
        time.sleep(.5)
app = sys.argv[2] if len(sys.argv) > 2 else 'Safari'
out = app.lower().replace(' ', '-')
subprocess.Popen(['open', '-a', f'/Applications/{app}.app', 'https://example.com'])   # it can hang on these machines
time.sleep(20 if app != 'Safari' else 6)
do('begin', task='Go to asenvra.com and fill in the booking form for me')
r = do('see')
print(json.dumps(r)[:1500])
if app == 'Google Chrome' and len(sys.argv) > 3:
    # The box is on top of a page in Safari. A click that would land on it has to be refused.
    subprocess.Popen(['open', '-a', 'Safari', 'https://asenvra.com/#book'])
    time.sleep(9)
    for _ in range(30):
        w = subprocess.run(['osascript', '-l', 'JavaScript', '-e', '''ObjC.import("CoreGraphics"); ObjC.bindFunction("CFMakeCollectable", ["id", ["void *"]]);
            JSON.stringify(ObjC.deepUnwrap($.CFMakeCollectable($.CGWindowListCopyWindowInfo(1, 0))).map(w => [w.kCGWindowOwnerName, w.kCGWindowLayer, w.kCGWindowBounds.X, w.kCGWindowBounds.Y, w.kCGWindowBounds.Width, w.kCGWindowBounds.Height]))'''], capture_output=True, text=True).stdout
        if 'UIAgent' in w:
            break
        time.sleep(2)
    print('windows', w)
    x = find('name', 'field')
    r = do('click', i=x['i'])
    print('GUARD click', 'ok' if not r['ok'] and 'Only he' in r['error'] else 'FAILED', r)
    for what, how in (('type', {'text': 'hello'}), ('keys', {'keys': 'enter'}), ('open', {'url': 'https://example.com'})):
        r = do(what, **how)
        print('GUARD', what, 'ok' if not r['ok'] and 'Only he' in r['error'] else 'FAILED', r)
    r = do('click', i=find('mobile', 'field')['i'])
    print('GUARD beside it', 'ok' if r['ok'] else 'FAILED', r)
    do('end')
    do('off')
    sys.exit()
film = subprocess.Popen(['screencapture', '-v', '-x', '-V', '30', f'film-{out}.mov'])
time.sleep(1.5)
t = time.time()
threading.Timer(1.6, lambda: subprocess.run(['screencapture', '-x', f'film-{out}-1.png'])).start()
do('open', url='https://asenvra.com')
print('there after', round(time.time() - t, 1))
click('Book a', 'link', 'button')
time.sleep(1.2)
if click('name', 'field'):
    threading.Timer(.7, lambda: subprocess.run(['screencapture', '-x', f'film-{out}-2.png'])).start()
    do('type', text='Tony Stark')
x = find('business', 'field') or find('company', 'field')
if x:
    do('click', i=x['i'])
    do('type', text='Stark Pools')
print(json.dumps(do('see'))[:2500])
threading.Timer(1.2, lambda: subprocess.run(['screencapture', '-x', f'film-{out}-3.png'])).start()
threading.Timer(3.5, lambda: do('answered')).start()
do('ask', text='Press \u201cBook meeting\u201d in ' + app + '?')
do('end')
film.wait(60)
do('off')
