"""Writes the reference vectors of O200kReferenceTests from tiktoken, the reference tokenizer.

Run by hand when the vectors change; neither the build nor the tests run it or need the network.
    pip install tiktoken==0.14.0
    python generate_o200k_vectors.py <this directory>
"""
import gzip
import hashlib
import random
import sys

import tiktoken

assert tiktoken.__version__ == "0.14.0", "the vectors are pinned to tiktoken 0.14.0"
ENC = tiktoken.get_encoding("o200k_base")


def pool(*ranges):
    return [chr(c) for a, b in ranges for c in range(a, b + 1)]


# Ranges are written out, so the cases do not depend on the Unicode version of the Python that runs this.
POOLS = [
    pool((0x61, 0x7A)), pool((0x41, 0x5A)), pool((0x30, 0x39)),
    list("!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~"), list("'''stmdrevlSTMDREVL\u017f"),
    [" ", " ", " ", "\t", "\n", "\r", "\r\n", "\x0b", "\x0c", "/"],
    ["\x85", "\xa0", "\u1680", "\u2028", "\u2029", "\u202f", "\u205f", "\u3000"] + pool((0x2000, 0x200A)),
    ["\x1c", "\x1f", "\u180e", "\u200b", "\u200d", "\u2060", "\ufeff", "\x00", "\x7f", "\x9f"],
    pool((0xC0, 0x24F), (0x370, 0x3FF), (0x400, 0x52F)), ["\u01c5", "\u01c8", "\u1f88", "\u02b0", "\u3005"],
    pool((0x300, 0x36F), (0x591, 0x5C7), (0x900, 0x97F), (0x20D0, 0x20F0)),
    pool((0x4E00, 0x4FFF)), pool((0x3040, 0x30FF)), pool((0xAC00, 0xAD00)), pool((0x600, 0x6FF), (0xE01, 0xE5B)),
    pool((0x1F300, 0x1F64F)), ["\ufe0f", "\U0001F1E6", "\U0001F3FD", "\U000E0061"],
    pool((0x2150, 0x218B), (0x2460, 0x249B), (0xFF10, 0xFF19), (0x1D7CE, 0x1D7FF)),
    pool((0x20000, 0x20100), (0x1D400, 0x1D4FF), (0x10400, 0x1044F), (0x31350, 0x31360), (0x2EBF0, 0x2EC00)),
    ["\ud800", "\udbff", "\udc00", "\udfff"],
    ["<|endoftext|>", "the ", "ing", "'s", "'LL", "  ", "\n\n", "!!!!", "....", "----", "====", "    "],
]


def cases():
    rng = random.Random(20261230)
    # Each contraction, in each case, with a word before it and after it; U+017F (long s) folds to s.
    for suffix in ["s", "t", "re", "ve", "m", "ll", "d", "\u017f", "x", "r", "l", "v"]:
        for spelled in sorted({suffix, suffix.upper(), suffix.capitalize()}):
            for text in (f"a'{spelled}", f"IT'{spelled}b", f" x'{spelled} y", f"\u4e2d'{spelled}"):
                yield text
    for _ in range(3000):
        chosen = rng.sample(POOLS, rng.randint(1, 5))
        yield "".join(rng.choice(rng.choice(chosen)) * (rng.randint(2, 12) if rng.random() < 0.08 else 1)
                      for _ in range(rng.randint(1, 40)))
    # Long runs, on both sides of the length from which the counter merges with a heap, and well past it.
    for unit in ["\u4e2d", "a", "A", " ", "\n", "!", "7", "\U0001F600", "\u0301", "\u3042", "ab", "Ab", "\u4e2d\u6587"]:
        for length in [49, 50, 99, 100, 101, 997]:
            yield unit * length
            yield "x " + unit * length + " y"
    for length in [99, 100, 101, 3000]:
        yield "".join(rng.choice(POOLS[11]) for _ in range(length))
        yield "".join(rng.choice(POOLS[0]) for _ in range(length))


def sweep():
    """Every Unicode scalar in three contexts, hashed per block of 4096 code points."""
    for block in range(0, 0x110000, 0x1000):
        digest = hashlib.sha256()
        for code in range(block, block + 0x1000):
            if 0xD800 <= code <= 0xDFFF:
                continue
            c = chr(code)
            for text in (f"a{c}b", f" {c}{c}1", f"'{c} A{c}\n"):
                digest.update(("".join(f"{i}," for i in ENC.encode_ordinary(text)) + ";").encode("ascii"))
        yield f"{block:06x}\t{digest.hexdigest()}"


def write(path, lines):
    with open(path, "wb") as raw, gzip.GzipFile(filename="", mode="wb", fileobj=raw, mtime=0) as packed:
        packed.write("".join(line + "\n" for line in lines).encode("ascii"))


target = sys.argv[1]
write(f"{target}/o200k-cases.tsv.gz", (
    text.encode("utf-16-le", "surrogatepass").hex() + "\t" + ",".join(map(str, ENC.encode_ordinary(text)))
    for text in cases()))
write(f"{target}/o200k-scalars.tsv.gz", sweep())
