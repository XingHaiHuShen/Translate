"""Rebuild the bundled dictionaries from fixed, checksum-verified open data; Python 3.10+."""
from __future__ import annotations

import argparse
from collections import defaultdict
from concurrent.futures import ThreadPoolExecutor
import gzip
import hashlib
import io
from pathlib import Path
import re
import tarfile
import unicodedata
import urllib.request
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
DATA = ROOT / "src/Translate.Core/Data"
OMW = "https://raw.githubusercontent.com/omwn/omw-data/406bf83b3c507a3d1f26e88252d5d66893fd36bf/wns/"
OPENCC = "https://raw.githubusercontent.com/BYVoid/OpenCC/556ed22496d650bd0b13b6c163be9814637970ae/data/dictionary/"
SOURCES = {
    "pwn": ("https://wordnetcode.princeton.edu/3.0/WNdb-3.0.tar.gz", "658b1ba191f5f98c2e9bae3e25c186013158f30ef779f191d2a44e5d25046dc8"),
    "cmn": (OMW + "cow/wn-data-cmn.tab", "379fd2e41d3e1395f9f27cf23a39c6181849ffb4020c14a07ed2a4d4dd651122"),
    "wik": ("https://download.freedict.org/dictionaries/eng-zho/2026.11.26/freedict-eng-zho-2026.11.26.src.tar.xz", "e0c93f5a4622bad1536b97d42bb09d978a0ffcc8fdfa9f645366e8e3af379a59"),
    "ced": ("https://github.com/oxalis-ink/cc-cedict/releases/download/1.0%2B20261007032622/cedict_1_0_ts_utf-8_mdbg.txt.gz", "00e6c188df0056c42c0448386d0b4f532aa805d9fdd87aef139f72b421ace2f4"),
    "char": (OPENCC + "TSCharacters.txt", "6b5a0a799bea2bb22c001f635eaa3fc2904310f0c08addbff275477a80ecf09a"),
    "phrase": (OPENCC + "TSPhrases.txt", "504169029c43f7f234b8e2ae470720af3657675c5574ff8aa0feb257e1dc5ce2"),
    "Princeton-WordNet-LICENSE.txt": (OMW + "eng/LICENSE", "879422521551f1933cdb75a56c89da11ffce2c800c9431052d7b66207b5c2c68"),
    "Chinese-Open-Wordnet-LICENSE.txt": (OMW + "cow/LICENSE", "81a3cb1f97e120581d67c71424f2de5dd96325d951f991e8a092147a2a4b2321"),
    "CC-BY-SA-4.0.txt": ("https://raw.githubusercontent.com/spdx/license-list-data/v3.27.0/text/CC-BY-SA-4.0.txt", "cde7883b9050a1104f4ac19a1572aafd6e5d7323b68351aaf51fbf4beba54966"),
}
HAN = re.compile(r"[\u3400-\u4dbf\u4e00-\u9fff\U00020000-\U000323af]")
PUNCT = str.maketrans({"\u2019": "'", "\u02bc": "'", "\u2010": "-", "\u2011": "-"})
POS = {"n": "名词", "v": "动词", "a": "形容词", "r": "副词", "adj": "形容词", "adv": "副词", "pn": "专有名词", "interjection": "感叹词",
       "pronoun": "代词", "conjunction": "连词", "determiner": "限定词", "numeral": "数词", "preposition": "介词", "postposition": "后置词",
       "prefix": "前缀", "suffix": "后缀", "particle": "小品词", "article": "冠词", "proverb": "谚语", "phraseologicalUnit": "短语", "symbol": "符号"}

def fetch(name):
    url, expected = SOURCES[name]
    req = urllib.request.Request(url, headers={"User-Agent": "Translate-offline-dictionary-import/1"})
    with urllib.request.urlopen(req, timeout=90) as res:
        buf = res.read(25_000_001)
    actual = hashlib.sha256(buf).hexdigest()
    if actual != expected:
        raise ValueError(f"{name}: unexpected SHA-256 {actual}")
    return name, buf

def clean(s):
    return " ".join(unicodedata.normalize("NFC", s).split())

def key(s):
    return clean(s).translate(PUNCT)

def uniq(seq):
    return list(dict.fromkeys(seq))

def simplified_converter(sources):
    mapping = {}
    for name in ("char", "phrase"):
        for line in sources[name].decode().splitlines():
            if line and not line.startswith("#"):
                src, dst = line.split("\t")
                mapping[src] = dst.split()[0]
    lengths = sorted({len(w) for w in mapping}, reverse=True)
    def simplify(text):
        i, parts = 0, []
        while i < len(text):
            for n in lengths:
                if i + n <= len(text) and (s := text[i:i+n]) in mapping:
                    parts.append(mapping[s]); i += n
                    break
            else:
                parts.append(text[i]); i += 1
        return "".join(parts)
    return simplify

def wordnet(sources, simplify):
    # Chinese lemmas in the same PWN 3.0 synset are synonyms for this particular concept.
    cn = defaultdict(list)
    for line in sources["cmn"].decode().splitlines():
        if line.startswith("#"): continue
        synset, kind, term = line.split("\t", 2)
        if kind != "cmn:lemma": continue
        term = simplify(clean(re.sub(r"(?<=\w)\+(?=\w)", "", term)))
        if term and HAN.search(term):
            cn[synset].append(term)
    with tarfile.open(fileobj=io.BytesIO(sources["pwn"])) as tar:
        # count is the English sense's tagged example count; rank is its index in WordNet.
        ranks = {}
        for line in tar.extractfile("dict/index.sense"):
            sensekey, offset, rank, count = line.decode("ascii").split()
            lemma, features = sensekey.split("%")
            pos = {"1": "n", "2": "v", "3": "a", "4": "r", "5": "a"}[features[0]]
            ranks[(lemma, offset, pos)] = (int(count), int(rank))
        groups = defaultdict(list)
        for pos, file in (("n", "noun"), ("v", "verb"), ("a", "adj"), ("r", "adv")):
            for line in tar.extractfile("dict/data." + file):
                if not line[:1].isdigit(): continue
                meta = line.split(b"|", 1)[0].decode("ascii").split()
                offset, size = meta[0], int(meta[3], 16)
                words = cn.get(offset + "-" + pos)
                if not words: continue
                # Avoid long indiscriminate synonym lists. Preserve source order on equal lengths.
                terms = sorted(uniq(words), key=lambda x: (len(x) == 1, len(x)))[:8]
                meaning = POS[pos] + " · " + "、".join(terms)
                for raw in meta[4:4 + 2*size:2]:
                    raw = re.sub(r"\((?:a|p|ip)\)$", "", raw)
                    head = key(raw.replace("_", " "))
                    if not re.search(r"[a-zA-Z]", head): continue
                    count, rank = ranks.get((raw.lower(), offset, pos), (0, 999))
                    groups[head].append(((-count, rank, "nvar".index(pos), offset), meaning))
    return {w: ("wordnet", uniq(s for _, s in sorted(rows))) for w, rows in groups.items()}

def supplement(sources, simplify, entries):
    n = {"t": "http://www.tei-c.org/ns/1.0"}
    groups = defaultdict(list)
    with tarfile.open(fileobj=io.BytesIO(sources["wik"])) as tar:
        xml = ET.parse(tar.extractfile("eng-zho/eng-zho.tei"))
    for entry in xml.findall(".//t:entry", n):
        head = key(entry.findtext("t:form/t:orth", "", n))
        if not head or head in entries or not re.search(r"[a-zA-Z]",head): continue
        pos = POS.get(entry.findtext("t:gramGrp/t:pos", "", n), "")
        for sense in entry.findall("t:sense", n):
            terms = [simplify(clean(x.text or "")) for x in sense.findall("t:cit[@type='trans']/t:quote", n)]
            terms = uniq(x for x in terms if HAN.search(x) and not re.search(r"[\[\]{}#|<>]", x))
            if terms:
                groups[head].append((pos + " · " if pos else "") + "、".join(terms[:8]))
    entries.update({k: ("wikdict", uniq(v)) for k, v in groups.items()})

def edit(entries):
    for row in (ROOT / "tools/dictionary-curation.tsv").read_text(encoding="utf-8").splitlines():
        if not row or row.startswith("#"): continue
        head, *senses = row.split("\t")
        if head != key(head) or not senses or len(senses) != len(set(senses)): raise ValueError(head)
        base = entries.get(head)
        entries[head] = (base[0] + "+edited" if base else "edited", senses)

CED_ROW = re.compile(r"^(\S+) (\S+) \[(.*?)\] /(.*)/$")
ZHREF = re.compile(r"([^\s/|,;()]+)\|([^\s/|\[\],;()]+)(?=\[)")
PINYIN_REF = re.compile(r"(?<=[\u3400-\u9fff])\[[^\[\]]+\]")
READING_ORDER = {"行": ["xing2", "hang2", "heng2"], "跑": ["pao3", "pao2"], "长": ["chang2", "zhang3"], "重": ["zhong4", "chong2"],
                 "还": ["hai2", "huan2"], "得": ["de2", "de5", "dei3"], "了": ["le5", "liao3"], "为": ["wei2", "wei4"]}
def accented(s):
    table = {"a": "āáǎà", "o": "ōóǒò", "e": "ēéěè", "i": "īíǐì", "u": "ūúǔù", "ü": "ǖǘǚǜ"}
    def syllable(m):
        part, tone = m[1].lower().replace("u:", "ü").replace("v", "ü"), int(m[2])
        vowels = [i for i, c in enumerate(part) if c in table]
        if tone < 5 and vowels:
            i = next((part.index(v) for v in ("a","e","ou") if v in part), vowels[-1])
            part = part[:i] + table[part[i]][tone - 1] + part[i+1:]
        return part
    return re.sub(r"([A-Za-z:üÜ]+)([1-5])", syllable, s).lower()

def cedict(sources):
    groups = defaultdict(list)
    for line in gzip.decompress(sources["ced"]).decode().splitlines():
        if line.startswith("#") or not line: continue
        m = CED_ROW.fullmatch(line)
        if not m: raise ValueError("Invalid CC-CEDICT row: " + line[:100])
        _, simp, pinyin, glosses = m.groups()
        head = key(simp)
        if not HAN.search(head): continue
        pron = pinyin.lower()
        for ix, raw in enumerate(glosses.split("/")):
            if raw.lstrip().startswith("CL:"): continue  # test before simplifying its references
            s = clean(PINYIN_REF.sub("", ZHREF.sub(r"\2", raw)))
            if not s or s.startswith("CL:"): continue  # list of associated measure words, not a translation
            metadata = bool(re.match(r"(?i)^(?:(?:old |archaic |obsolete )?variant of|also pr\.|also written|see also|see |used in )", s))
            proper = pinyin[:1].isupper() or s.lower().startswith("surname ")
            order = READING_ORDER.get(head, [])
            pref = order.index(pron) if pron in order else len(order)
            groups[head].append(((metadata, proper, ix, pref, len(groups[head])), pron, s))
    result = {}
    for head, rows in groups.items():
        readings = {p for _, p, _ in rows}
        senses = [((accented(p) + " · ") if len(readings) > 1 else "") + s for _, p, s in sorted(rows)]
        result[head] = uniq(senses)
    return result

def tsv(rows):
    return ("\n".join("\t".join([w, *rows[w]]) for w in sorted(rows)) + "\n").encode()

def gz(data):
    out = io.BytesIO()
    with gzip.GzipFile(filename="", mode="wb", fileobj=out, mtime=0, compresslevel=9) as f: f.write(data)
    return out.getvalue()

def verify_bundled():
    """Validate committed assets offline, including common senses and CEDICT classifier removal."""
    counts = []
    for filename, english in (("words-en-zh.tsv.gz", True), ("words-zh-en.tsv.gz", False)):
        rows = {}
        previous = ""
        for line in gzip.decompress((DATA / filename).read_bytes()).decode("utf-8").splitlines():
            head, *fields = line.split("\t")
            if english:
                if not fields or fields.pop(0) not in {"@src=wordnet", "@src=wikdict", "@src=wordnet+edited", "@src=wikdict+edited", "@src=edited"}:
                    raise ValueError("Invalid source for " + head)
            if head != key(head) or not head or head <= previous or not fields or not all(fields) or len(set(fields)) != len(fields):
                raise ValueError("Invalid row for " + head)
            rows[head], previous = fields, head
        if english:
            probes = {"bank": ["银行", "河岸"], "light": ["光线", "轻的"], "run": ["奔跑", "运转"], "set": ["放置", "集合"], "current": ["当前", "电流"],
                      "present": ["礼物", "在场"], "over": ["在……上方", "重新"], "under": ["在……下面", "少于"], "above": ["上方", "上文"], "below": ["下方", "下文"]}
            if not rows["address"][0].startswith("名词 · 地址") or "我（主格）" not in rows["I"][0]:
                raise ValueError("Common-sense ordering regression")
            for head, terms in probes.items():
                if not all(any(term in s for s in rows[head]) for term in terms): raise ValueError("Missing common sense for " + head)
        else:
            if rows["银行"] != ["bank"] or "个" in rows["意思"] or "项" in rows["研究"] or not any("row; line" in s for s in rows["行"]):
                raise ValueError("CC-CEDICT sense or classifier regression")
        counts.append((filename, len(rows)))
    print("Offline corpus checks passed:", counts)

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--check", action="store_true", help="rebuild in memory and compare the uncompressed data and license files")
    mode.add_argument("--verify", action="store_true", help="validate the committed dictionaries offline; no network")
    args = parser.parse_args()
    if args.verify:
        verify_bundled()
        return
    with ThreadPoolExecutor(max_workers=6) as pool: sources = dict(pool.map(fetch, SOURCES))
    simp = simplified_converter(sources)
    english = wordnet(sources, simp)
    supplement(sources, simp, english)
    edit(english)
    cn = cedict(sources)
    eng = {k: ["@src=" + src, *v] for k,(src,v) in english.items()}
    if not args.check: DATA.mkdir(parents=True, exist_ok=True)
    for name, rows in (("words-en-zh.tsv.gz", eng), ("words-zh-en.tsv.gz", cn)):
        raw = tsv(rows); file = DATA / name
        if args.check:
            if gzip.decompress(file.read_bytes()) != raw: raise ValueError("Data mismatch: " + name)
        else: file.write_bytes(gz(raw))
        print(name, len(rows), "headwords;", "uncompressed sha256", hashlib.sha256(raw).hexdigest())
    for name, data in sources.items():
        if name.endswith(".txt"):
            if args.check:
                if (DATA / name).read_bytes().replace(b"\r\n", b"\n") != data.replace(b"\r\n", b"\n"): raise ValueError("License mismatch: " + name)
            else: (DATA / name).write_bytes(data)
    verify_bundled()

if __name__ == "__main__":
    main()
