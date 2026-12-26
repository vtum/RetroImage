"""Builds BIN/CUE test images from an ISO for chdman (used by CI).

Writes <out>/data.bin + data.cue (one Mode 1 track with real EDC/ECC, so chdman
strips and later rebuilds the ECC) and <out>/mixed.bin + mixed.cue (data track
followed by a 3-second audio track).
"""
import math
import os
import sys


def edc_table():
    table = []
    for i in range(256):
        edc = i
        for _ in range(8):
            edc = (edc >> 1) ^ (0xD8018001 if edc & 1 else 0)
        table.append(edc)
    return table


EDC = edc_table()
F = [0] * 256
B = [0] * 256
for i in range(256):
    j = ((i << 1) ^ (0x11D if i & 0x80 else 0)) & 0xFF
    F[i] = j
    B[i ^ j] = i


def edc(data):
    v = 0
    for b in data:
        v = (v >> 8) ^ EDC[(v ^ b) & 0xFF]
    return v


def ecc_block(sector, major_count, minor_count, major_mult, minor_inc, dest):
    src = 0x0C
    size = major_count * minor_count
    for major in range(major_count):
        index = (major >> 1) * major_mult + (major & 1)
        a = b = 0
        for _ in range(minor_count):
            t = sector[src + index]
            index += minor_inc
            if index >= size:
                index -= size
            a ^= t
            b ^= t
            a = F[a]
        a = B[F[a] ^ b]
        sector[dest + major] = a
        sector[dest + major + major_count] = a ^ b


def bcd(v):
    return ((v // 10) << 4) | (v % 10)


def mode1_sector(lba, data):
    s = bytearray(2352)
    s[0:12] = bytes([0] + [0xFF] * 10 + [0])
    a = lba + 150
    s[12:16] = bytes([bcd(a // 75 // 60), bcd(a // 75 % 60), bcd(a % 75), 1])
    s[16:2064] = data
    e = edc(s[0:0x810])
    s[0x810:0x814] = e.to_bytes(4, "little")
    ecc_block(s, 86, 24, 2, 86, 0x81C)
    ecc_block(s, 52, 43, 86, 88, 0x8C8)
    return bytes(s)


def msf(frames):
    return f"{frames // 75 // 60:02d}:{frames // 75 % 60:02d}:{frames % 75:02d}"


def main():
    iso_path, out = sys.argv[1], sys.argv[2]
    os.makedirs(out, exist_ok=True)
    iso = open(iso_path, "rb").read()
    sectors = len(iso) // 2048
    data = b"".join(mode1_sector(i, iso[i * 2048:(i + 1) * 2048]) for i in range(sectors))

    with open(os.path.join(out, "data.bin"), "wb") as f:
        f.write(data)
    with open(os.path.join(out, "data.cue"), "w") as f:
        f.write('FILE "data.bin" BINARY\n  TRACK 01 MODE1/2352\n    INDEX 01 00:00:00\n')

    # 3 seconds of a stereo sine wave (FLAC-friendly audio).
    frames = 3 * 75
    samples = bytearray()
    for n in range(frames * 588):
        v = int(8000 * math.sin(2 * math.pi * 440 * n / 44100))
        samples += v.to_bytes(2, "little", signed=True) * 2
    with open(os.path.join(out, "mixed.bin"), "wb") as f:
        f.write(data)
        f.write(samples)
    with open(os.path.join(out, "mixed.cue"), "w") as f:
        f.write('FILE "mixed.bin" BINARY\n  TRACK 01 MODE1/2352\n    INDEX 01 00:00:00\n'
                f'  TRACK 02 AUDIO\n    INDEX 01 {msf(sectors)}\n')
    print(f"{sectors} data sectors, {frames} audio frames")


if __name__ == "__main__":
    main()
