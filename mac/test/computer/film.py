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
subprocess.run(['osascript', '-e', 'tell application "Finder" to get bounds of window of desktop'])
subprocess.run(['open', '-a', 'Safari', 'https://example.com'])
time.sleep(6)
do('begin', task='Go to asenvra.com and fill in the booking form for me')
do('see')
film = subprocess.Popen(['screencapture', '-v', '-x', '-V', '38', 'film.mov'])
time.sleep(1.5)
do('open', url='https://asenvra.com')
do('see')
subprocess.run(['screencapture', '-x', 'film-1.png'])
time.sleep(.8)
click('Book a 15-minute call', 'link', 'button')
time.sleep(1.2)
if click('Your name', 'field'):
    threading.Timer(.9, lambda: subprocess.run(['screencapture', '-x', 'film-2.png'])).start()
    do('type', text='Tony Stark')
if click('Business name', 'field'):
    do('type', text='Stark Pools')
x = find('Book meeting', 'button')
threading.Timer(1.2, lambda: subprocess.run(['screencapture', '-x', 'film-3.png'])).start()
threading.Timer(4, lambda: do('answered')).start()
do('ask', text='press \u201cBook meeting\u201d in Safari')
do('end')
film.wait(60)
do('off')
