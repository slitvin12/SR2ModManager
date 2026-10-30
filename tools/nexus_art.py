# nexus_art.py — картинки модов из справочника (Shared/KnownMods.cs) со страниц Nexus Mods → Launcher/nexus/<id>.jpg (384×216).
# Запуск: python tools/nexus_art.py [--force]. Нужны Pillow и сеть (публичный GraphQL API Nexus, без ключа).
# Картинки принадлежат авторам модов; в лаунчере они только помогают узнать мод и ведут на его страницу.
import io, json, os, re, subprocess, sys, urllib.request
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, 'Launcher', 'nexus')
W, H = 384, 216
UA = 'SR2ModManager-art/1.0 (+https://github.com/slitvin12/SR2ModManager)'


def post(query):
    body = json.dumps({'query': query}).encode()
    try:
        req = urllib.request.Request('https://api.nexusmods.com/v2/graphql', data=body, headers={'Content-Type': 'application/json', 'User-Agent': UA})
        return json.load(urllib.request.urlopen(req, timeout=60))
    except Exception as e:
        print('urllib:', e, '→ curl')
        r = subprocess.run(['curl', '-s', '-m', '60', '-X', 'POST', 'https://api.nexusmods.com/v2/graphql', '-H', 'Content-Type: application/json', '--data-binary', '@-'],
                           input=body, capture_output=True)
        return json.loads(r.stdout)


def get(url):
    try:
        req = urllib.request.Request(url, headers={'User-Agent': UA})
        return urllib.request.urlopen(req, timeout=60).read()
    except Exception as e:
        print('urllib:', e, '→ curl')
        return subprocess.run(['curl', '-s', '-L', '-m', '60', url], capture_output=True).stdout


def main():
    force = '--force' in sys.argv
    src = open(os.path.join(ROOT, 'Shared', 'KnownMods.cs'), encoding='utf-8').read()
    ids = sorted({int(x) for x in re.findall(r'\bM\((\d+),', src)})
    os.makedirs(OUT, exist_ok=True)
    nodes = {}
    for i in range(0, len(ids), 15):
        part = ','.join('{gameDomain:"slimerancher2",modId:%d}' % x for x in ids[i:i + 15])
        r = post('query { legacyModsByDomain(ids: [%s]) { nodes { modId name author pictureUrl thumbnailUrl } } }' % part)
        for n in r['data']['legacyModsByDomain']['nodes']:
            nodes[n['modId']] = n
    made, kept, missing, total = 0, 0, [], 0
    for mid in ids:
        dst = os.path.join(OUT, f'{mid}.jpg')
        n = nodes.get(mid)
        url = n and (n.get('pictureUrl') or n.get('thumbnailUrl'))
        if not url:
            missing.append(mid); continue
        if os.path.exists(dst) and not force:
            kept += 1; total += os.path.getsize(dst); continue
        data = get(url)
        try:
            im = Image.open(io.BytesIO(data))
            im.load()
        except Exception as e:
            print(mid, 'not an image:', e); missing.append(mid); continue
        if im.mode in ('RGBA', 'LA', 'P'):
            im = im.convert('RGBA')
            bg = Image.new('RGBA', im.size, (34, 38, 46, 255)); bg.alpha_composite(im); im = bg
        im = im.convert('RGB')
        # по центру, с обрезкой до 16:9
        sw, sh = im.size
        if sw / sh > W / H:
            nw = round(sh * W / H); im = im.crop(((sw - nw) // 2, 0, (sw - nw) // 2 + nw, sh))
        else:
            nh = round(sw * H / W); im = im.crop((0, (sh - nh) // 2, sw, (sh - nh) // 2 + nh))
        im = im.resize((W, H), Image.LANCZOS)
        im.save(dst, 'JPEG', quality=84, optimize=True, progressive=False)
        made += 1; total += os.path.getsize(dst)
        print(mid, n['name'], f'{sw}x{sh}', os.path.getsize(dst))
    with open(os.path.join(OUT, 'SOURCES.txt'), 'w', encoding='utf-8') as f:
        f.write('Картинки — со страниц модов на Nexus Mods, права принадлежат их авторам (собрано tools/nexus_art.py).\n')
        for mid in ids:
            n = nodes.get(mid)
            if n: f.write(f"{mid}\t{n['name']}\t{n['author']}\thttps://www.nexusmods.com/slimerancher2/mods/{mid}\t{n.get('pictureUrl') or ''}\n")
    print(json.dumps({'ids': len(ids), 'made': made, 'kept': kept, 'missing': missing, 'kb': round(total / 1024)}))


if __name__ == '__main__':
    main()
