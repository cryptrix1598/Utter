"""Plays "songs" in a pretend Spotify the way A.T.L.A.S. does, and checks what happened. Runs against both apps.

usage: test.py KEY        (Utter, or mac/test/computer/main.swift, must be running with that coach key, and the pretend Spotify installed)
"""
import hashlib, hmac, http.client, json, os, subprocess, sys, threading, time

KEY, SITE, MAC = sys.argv[1], 'https://aios2-cloud.vercel.app', sys.platform == 'darwin'
TOKEN = hmac.new(KEY.encode(), b'atlas-computer-v1', hashlib.sha256).hexdigest()
ONE, TWO = '5t9KtCfnu8wQui1G6IqqBR', '0kPmcPPkjoyfLhUwHLWrk0'
bad = 0


def ask(what, **more):
    c = http.client.HTTPConnection('127.0.0.1', 47600, timeout=100)
    c.request('POST', '/atlas', json.dumps({'do': what, **more}), {'Host': '127.0.0.1:47600', 'Origin': SITE, 'X-Atlas-Key': TOKEN, 'Content-Type': 'application/json'})
    return c, c.getresponse()


def do(what, **more):
    t = time.time()
    r = json.loads(ask(what, **more)[1].read())
    print(f'     {what} {json.dumps(more)} -> {json.dumps(r)[:170]} ({time.time() - t:.2f}s)', flush=True)
    return r


def ok(name, good, extra=''):
    global bad
    bad += not good
    print('ok  ' if good else 'FAIL', name, extra, flush=True)


for _ in range(40):
    try:
        ask('ping')
        break
    except OSError:
        time.sleep(1)

ok('no music while the switch is off', do('play', track=ONE)['ok'] is False)
do('on')
ok('only real song links', do('play', track='x"; do shell script "id')['ok'] is False)
r = do('play', track=ONE)   # Spotify isn't open yet
ok('opens Spotify and plays', r.get('playing') is True and r.get('title') == 'Song ' + ONE[-4:], r)
t = time.time()
r = do('play', track=TWO)
ok('changes the song', r.get('title') == 'Song ' + TWO[-4:] and r.get('artist') == 'Test Artist', r)
ok('quickly', time.time() - t < 2.5, f'{time.time() - t:.2f}s')
if MAC:
    front = subprocess.run(['osascript', '-e', 'tell application "System Events" to name of first process whose frontmost is true'], capture_output=True, text=True, timeout=20).stdout.strip()
else:
    import ctypes
    b = ctypes.create_unicode_buffer(200)
    ctypes.windll.user32.GetWindowTextW(ctypes.windll.user32.GetForegroundWindow(), b, 200)
    front = b.value
ok('Spotify stays out of the way', 'Test Artist' not in front and 'Spotify' not in front, front)

# Is there sound on this machine at all?
sound = MAC or 'volume' in r
if sound:
    ok('sets the volume', do('volume', to=60).get('volume') == 60 and abs(do('now')['volume'] - 60) <= 1)
    ok('turns it up', do('volume', by=15).get('volume') == 75)
    do('duck', on=True)
    ok('louder while he talks counts for later', do('volume', by=5).get('volume') == 80)
    do('duck', on=False)
    ok('comes back up when he is done', abs(do('now')['volume'] - 80) <= 1)
else:
    print('     no speakers on this machine: skipping volume')

lines, c = [], None
c, r = ask('hear')
threading.Thread(target=lambda: [lines.append((time.time(), json.loads(x))) for x in iter(r.readline, b'')], daemon=True).start()
time.sleep(3)
got = [x for _, x in lines]
if got and isinstance(got[0], dict):
    print('     cannot hear on this machine:', got[0])
elif sound:
    low, high = (sum(sum(x[a:b]) for x in got[10:]) / max(1, len(got) - 10) for a, b in ((0, 8), (10, 24)))
    ok('hears the low note as bass', len(got) > 60 and low > 50 and low > high * 5, f'{len(got)} readings in 3 s, bass {low:.0f}, rest {high:.0f}')
    t0 = time.time()
    do('pause')
    time.sleep(1)
    ok('hears it stop', sum(lines[-1][1]) < low / 10, lines[-1][1])
    if sound:
        do('resume')
        do('duck', on=True)
        r.close(); c.close()
        time.sleep(1.5)
        ok('volume comes back if the page disappears', abs(do('now')['volume'] - 80) <= 1)
ok('pauses', (do('pause'), time.sleep(.4), do('now'))[2]['playing'] is False)
ok('plays on', (do('resume'), time.sleep(.4), do('now'))[2]['playing'] is True)
if not MAC:
    open(os.path.join(os.path.dirname(sys.argv[2]), 'wait'), 'w').close()   # a Spotify that shows the song and waits
    r = do('play', track=ONE, title='Song ' + ONE[-4:] + ' (feat. Someone)')
    ok('presses the song\'s own play button', r.get('title') == 'Song ' + ONE[-4:], r)
do('off')
ok('switch off', do('now')['ok'] is False)
print(f'{bad} FAILED' if bad else 'all music checks pass')
sys.exit(bad)
