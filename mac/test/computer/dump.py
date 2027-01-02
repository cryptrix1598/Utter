"""Opens real websites with A.T.L.A.S.'s hands and saves what he sees, next to a picture of the screen.

usage: dump.py KEY OUT BROWSER_EXE
"""
import hashlib, hmac, http.client, json, os, subprocess, sys, time

KEY, OUT, EXE = sys.argv[1:4]
TOKEN = hmac.new(KEY.encode(), b'atlas-computer-v1', hashlib.sha256).hexdigest()
os.makedirs(OUT, exist_ok=True)


def do(what, **more):
    t = time.time()
    c = http.client.HTTPConnection('127.0.0.1', 47600, timeout=60)
    c.request('POST', '/atlas', json.dumps({'do': what, **more}), {'Host': '127.0.0.1:47600', 'Origin': 'https://aios2-cloud.vercel.app', 'X-Atlas-Key': TOKEN, 'Content-Type': 'application/json'})
    r = json.loads(c.getresponse().read())
    print(what, json.dumps(more)[:90], '->', json.dumps(r)[:110], f'({time.time() - t:.2f}s)', flush=True)
    return r


def shot(name):
    subprocess.run(['powershell', '-NoProfile', '-Command', f"Add-Type -AssemblyName System.Windows.Forms, System.Drawing; $b=[Windows.Forms.SystemInformation]::VirtualScreen; $m=New-Object Drawing.Bitmap $b.Width,$b.Height; [Drawing.Graphics]::FromImage($m).CopyFromScreen($b.Location,[Drawing.Point]::Empty,$b.Size); $m.Save('{os.path.abspath(OUT)}\\{name}.png')"])


for _ in range(30):
    try:
        do('on')
        break
    except OSError:
        time.sleep(.5)
subprocess.Popen([EXE, '--no-first-run', '--no-default-browser-check', '--start-maximized', 'https://example.com'])
time.sleep(9)
do('begin', task='Look around', pace='quick')
SITES = {
    'amazon': 'https://www.amazon.com/s?k=desk+lamp', 'youtube': 'https://www.youtube.com/results?search_query=lofi', 'google': 'https://www.google.com/search?q=pool+builders+new+jersey',
    'wikipedia': 'https://en.wikipedia.org/wiki/Swimming_pool', 'ebay': 'https://www.ebay.com/sch/i.html?_nkw=desk+lamp', 'github': 'https://github.com/explore', 'weather': 'https://weather.com', 'bing': 'https://www.bing.com/search?q=desk+lamp',
}
for name, url in SITES.items():
    do('open', url=url)
    looks = []
    t = time.time()
    for n in range(5):
        v = do('see')
        looks.append({'at': round(time.time() - t, 2), 'n': len(v.get('items', [])), 'title': v.get('title')})
        time.sleep(.5)
    json.dump({'looks': looks, 'view': v}, open(f'{OUT}/{name}.json', 'w'), indent=1)
    print(name, looks, flush=True)
    shot(name)
# What he gets when he looks right after a click, the way he works today.
do('open', url='https://en.wikipedia.org/wiki/Swimming_pool')
v = do('see')
x = next((x for x in v['items'] if x['role'] == 'link' and 12 < x['y'] < 90 and x['x'] > 20 and len(x['name']) > 5), None)
t = time.time()
if x:
    do('click', i=x['i'])
    for n in range(6):
        w = do('see')
        print('CLICK', x['name'], f'{time.time() - t:.2f}s', w.get('title'), w.get('url'), len(w.get('items', [])), flush=True)
do('end')
do('off')
