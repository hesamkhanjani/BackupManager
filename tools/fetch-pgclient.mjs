#!/usr/bin/env node
// Builds tools/pgclient/postgresql-<version>-<rid>.tar.gz: pg_dumpall, pg_dump and psql plus every library they load.
// The publish scripts put it into the package; on startup the app unpacks it when no suitable client is installed.
//
//   win-x64      official EDB binaries zip (https://www.enterprisedb.com/download-postgresql-binaries)
//   linux-x64    conda-forge builds (glibc >= 2.17, so they run on practically any distribution)
//   linux-arm64  conda-forge builds
//
// Usage: node tools/fetch-pgclient.mjs [rid...]        (default: win-x64 linux-x64)
// Needs Node 22.15+ (zstd support in node:zlib).
import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { Readable } from 'node:stream';
import { pipeline } from 'node:stream/promises';

const EXES = ['pg_dumpall', 'pg_dump', 'psql'];
const WINDOWS_VERSIONS = ['18.6-1', '18.5-1', '18.4-1'];
const CONDA_SUBDIR = { 'linux-x64': 'linux-64', 'linux-arm64': 'linux-aarch64' };
// Runtime dependencies of the server build that the client tools never load.
const CONDA_SKIP = /^(__.*|icu|libllvm.*|libxml2.*|libxslt|liburing|tzcode|tzdata|libstdcxx.*|ca-certificates|_openmp_mutex|_libgcc_mutex|libgomp|libiconv|liblzma|xz)$/;
// Provided by glibc itself on every Linux system.
const GLIBC = new Set(['libc.so.6', 'libm.so.6', 'libdl.so.2', 'libpthread.so.0', 'librt.so.1', 'libresolv.so.2',
    'ld-linux-x86-64.so.2', 'ld-linux-aarch64.so.1', 'libutil.so.1']);
// Part of every supported Windows version (Windows 10 / Server 2016 and later ship the Universal CRT).
const WINDOWS_DLLS = new Set(['kernel32.dll', 'advapi32.dll', 'user32.dll', 'shell32.dll', 'ws2_32.dll', 'secur32.dll',
    'wldap32.dll', 'crypt32.dll', 'bcrypt.dll', 'ntdll.dll', 'ole32.dll', 'oleaut32.dll', 'shlwapi.dll', 'userenv.dll',
    'iphlpapi.dll', 'gdi32.dll', 'msvcrt.dll', 'rpcrt4.dll', 'version.dll', 'netapi32.dll', 'mpr.dll', 'dnsapi.dll',
    'normaliz.dll', 'comdlg32.dll', 'winmm.dll', 'psapi.dll', 'dbghelp.dll', 'ucrtbase.dll', 'sspicli.dll']);

const outDir = path.join(import.meta.dirname, 'pgclient');
const cacheDir = path.join(outDir, '.cache');
fs.mkdirSync(cacheDir, { recursive: true });

const rids = process.argv.slice(2).length ? process.argv.slice(2) : ['win-x64', 'linux-x64'];
for (const rid of rids) {
    const { version, files } = rid === 'win-x64' ? await windows() : await linux(rid);
    for (const old of fs.readdirSync(outDir).filter(f => f.endsWith(`-${rid}.tar.gz`))) fs.rmSync(path.join(outDir, old));
    const target = path.join(outDir, `postgresql-${version}-${rid}.tar.gz`);
    fs.writeFileSync(target, zlib.gzipSync(tar(files), { level: 9 }));
    console.log(`Created ${target} (${(fs.statSync(target).size / 1048576).toFixed(1)} MB, ${files.length} files)`);
}

// ---------- Windows ----------

async function windows() {
    let version, zipPath;
    for (const v of WINDOWS_VERSIONS) {
        const url = `https://get.enterprisedb.com/postgresql/postgresql-${v}-windows-x64-binaries.zip`;
        if ((await fetch(url, { method: 'HEAD' })).ok) {
            version = v.split('-')[0];
            zipPath = await download(url, `postgresql-${v}-windows-x64-binaries.zip`);
            break;
        }
    }
    if (!version) throw new Error('No EDB binaries zip found for ' + WINDOWS_VERSIONS.join(', '));

    const zip = readZip(fs.readFileSync(zipPath));
    // pgsql\bin first; the VC++ runtime (vcruntime140.dll) only ships elsewhere in the zip (pgAdmin's Python).
    const bin = new Map();
    for (const e of zip.entries) {
        const m = /^pgsql\/(bin\/)?(?:.*\/)?([^/]+\.(?:exe|dll))$/i.exec(e.name);
        if (m && (m[1] || !bin.has(m[2].toLowerCase()))) bin.set(m[2].toLowerCase(), e);
    }

    const files = [], seen = new Set(), unresolved = new Set();
    const queue = EXES.map(e => `${e}.exe`);
    while (queue.length) {
        const name = queue.shift().toLowerCase();
        if (seen.has(name)) continue;
        seen.add(name);
        const entry = bin.get(name);
        if (!entry) { unresolved.add(name); continue; }
        const data = zip.read(entry);
        files.push({ name: `bin/${path.basename(entry.name)}`, data, mode: 0o755 });
        queue.push(...peImports(data));
    }
    // Everything not shipped in pgsql\bin must be part of Windows itself.
    const missing = [...unresolved].filter(d => !/^(api-ms-|ext-ms-)/.test(d) && !WINDOWS_DLLS.has(d));
    if (missing.length) throw new Error('Windows build needs DLLs that are neither bundled nor part of Windows: ' + missing.join(', '));
    files.push(notice(version, 'EDB PostgreSQL binaries for Windows x64', 'https://www.enterprisedb.com/download-postgresql-binaries'));
    return { version, files };
}

/** DLL names from the import and delay-import tables of a PE32+ image. */
function peImports(buf) {
    const pe = buf.readUInt32LE(0x3c);
    const sections = buf.readUInt16LE(pe + 6);
    const optSize = buf.readUInt16LE(pe + 20);
    const opt = pe + 24;
    if (buf.readUInt16LE(opt) !== 0x20b) throw new Error('not a PE32+ image');
    const dir = i => ({ rva: buf.readUInt32LE(opt + 112 + i * 8), size: buf.readUInt32LE(opt + 116 + i * 8) });
    const table = opt + optSize;
    const toOffset = rva => {
        for (let i = 0; i < sections; i++) {
            const s = table + i * 40;
            const va = buf.readUInt32LE(s + 12), size = Math.max(buf.readUInt32LE(s + 8), buf.readUInt32LE(s + 16));
            if (rva >= va && rva < va + size) return rva - va + buf.readUInt32LE(s + 20);
        }
        throw new Error('RVA outside sections');
    };
    const cstr = off => buf.toString('latin1', off, buf.indexOf(0, off));
    const names = [];
    const imports = dir(1);
    if (imports.rva) {
        for (let d = toOffset(imports.rva); buf.readUInt32LE(d + 12) !== 0; d += 20) names.push(cstr(toOffset(buf.readUInt32LE(d + 12))));
    }
    const delayed = dir(13);
    if (delayed.rva) {
        for (let d = toOffset(delayed.rva); buf.readUInt32LE(d + 4) !== 0; d += 32) names.push(cstr(toOffset(buf.readUInt32LE(d + 4))));
    }
    return names;
}

// ---------- Linux (conda-forge) ----------

async function linux(rid) {
    const subdir = CONDA_SUBDIR[rid];
    if (!subdir) throw new Error('Unsupported runtime ' + rid);

    // The newest postgresql build, then its runtime dependencies (transitively).
    const pg = pick(await condaFiles('postgresql', subdir), []);
    const packages = new Map([['postgresql', pg]]);
    const queue = [...pg.attrs.depends];
    while (queue.length) {
        const spec = queue.shift();
        const name = spec.split(' ')[0];
        if (CONDA_SKIP.test(name) || packages.has(name)) continue;
        const file = pick(await condaFiles(name, subdir), spec.split(' ').slice(1));
        packages.set(name, file);
        queue.push(...file.attrs.depends);
    }

    // Every file of every package, keyed by its path inside the conda prefix.
    const tree = new Map();
    const licenses = [];
    for (const [name, file] of packages) {
        const local = await download('https:' + file.download_url, path.basename(file.basename));
        const zip = readZip(fs.readFileSync(local));
        for (const e of zip.entries) {
            if (!e.name.endsWith('.tar.zst')) continue;
            const entries = untar(zlib.zstdDecompressSync(zip.read(e)));
            for (const t of entries) {
                if (e.name.startsWith('pkg-')) tree.set(t.name, t);
                else if (t.name.startsWith('info/licenses/') && t.type === 'file')
                    licenses.push({ name: `licenses/${name}/${t.name.slice('info/licenses/'.length)}`, data: t.data, mode: 0o644 });
            }
        }
        console.log(`  ${name} ${file.version} (${file.attrs.build})`);
    }

    const resolve = p => {
        for (let i = 0, t = tree.get(p); t; t = tree.get(p), i++) {
            if (t.type === 'file') return t;
            if (t.type !== 'symlink' || i > 10) return undefined;
            p = path.posix.normalize(path.posix.join(path.posix.dirname(p), t.link));
        }
    };

    const files = [], seen = new Set(), unresolved = new Set();
    const queue2 = EXES.map(e => `bin/${e}`);
    while (queue2.length) {
        const p = queue2.shift();
        if (seen.has(p)) continue;
        seen.add(p);
        const t = resolve(p);
        if (!t) { unresolved.add(path.posix.basename(p)); continue; }
        files.push({ name: p, data: t.data, mode: 0o755 });
        for (const lib of elfNeeded(t.data)) {
            if (!GLIBC.has(lib)) queue2.push(`lib/${lib}`);
        }
    }
    if (unresolved.size) throw new Error('Linux build needs libraries that were not found: ' + [...unresolved].join(', '));
    files.push(...licenses);
    files.push(notice(pg.version, `conda-forge PostgreSQL ${pg.version} (${pg.attrs.build}) for ${subdir}`,
        'https://anaconda.org/conda-forge/postgresql', [...packages].map(([n, f]) => `${n} ${f.version} ${f.attrs.build}`)));
    return { version: pg.version, files };
}

async function condaFiles(name, subdir) {
    const res = await fetch(`https://api.anaconda.org/package/conda-forge/${name}`);
    if (!res.ok) throw new Error(`conda-forge package ${name}: HTTP ${res.status}`);
    // Only the stable channel ("main"); release candidates live under labels such as postgresql_rc.
    return (await res.json()).files.filter(f => f.attrs.subdir === subdir && f.labels?.includes('main'));
}

/** Newest build that satisfies a conda constraint such as [">=3.5.8,<4.0a0"] or ["18.6", "h3883810_3"]. */
function pick(files, constraint) {
    const [range, build] = constraint;
    const ok = f => {
        if (build && f.attrs.build !== build) return false;
        if (!range) return true;
        return range.split(',').every(c => {
            const m = /^(>=|<=|>|<|==|!=)?(.+)$/.exec(c);
            const op = m[1] ?? '==', v = m[2];
            if (op === '==' && v.endsWith('*')) return f.version.startsWith(v.slice(0, -1));
            const cmp = compare(f.version, v);
            return { '>=': cmp >= 0, '<=': cmp <= 0, '>': cmp > 0, '<': cmp < 0, '==': cmp === 0, '!=': cmp !== 0 }[op];
        });
    };
    const candidates = files.filter(ok).sort((a, b) => compare(b.version, a.version) || (b.upload_time > a.upload_time ? 1 : -1));
    if (!candidates.length) throw new Error(`no conda build matches ${constraint.join(' ')}`);
    return candidates[0];
}

function compare(a, b) {
    const parts = v => v.replace(/[a-z].*$/i, '').split('.').map(Number);
    const x = parts(a), y = parts(b);
    for (let i = 0; i < Math.max(x.length, y.length); i++) {
        const d = (x[i] ?? 0) - (y[i] ?? 0);
        if (d) return d;
    }
    return 0;
}

/** DT_NEEDED entries of a 64-bit little-endian ELF file. */
function elfNeeded(buf) {
    if (buf.readUInt32BE(0) !== 0x7f454c46 || buf[4] !== 2 || buf[5] !== 1) throw new Error('not a 64-bit little-endian ELF file');
    const phoff = Number(buf.readBigUInt64LE(0x20)), phsize = buf.readUInt16LE(0x36), phnum = buf.readUInt16LE(0x38);
    const loads = [];
    let dynamic;
    for (let i = 0; i < phnum; i++) {
        const p = phoff + i * phsize;
        const type = buf.readUInt32LE(p);
        const seg = { offset: Number(buf.readBigUInt64LE(p + 8)), vaddr: Number(buf.readBigUInt64LE(p + 16)), size: Number(buf.readBigUInt64LE(p + 32)) };
        if (type === 1) loads.push(seg);
        if (type === 2) dynamic = seg;
    }
    if (!dynamic) return [];
    const toOffset = va => {
        const s = loads.find(l => va >= l.vaddr && va < l.vaddr + l.size);
        if (!s) throw new Error('address outside segments');
        return va - s.vaddr + s.offset;
    };
    const needed = [];
    let strtab;
    for (let d = dynamic.offset; d < dynamic.offset + dynamic.size; d += 16) {
        const tag = Number(buf.readBigUInt64LE(d)), val = Number(buf.readBigUInt64LE(d + 8));
        if (tag === 0) break;
        if (tag === 1) needed.push(val);
        if (tag === 5) strtab = toOffset(val);
    }
    return needed.map(n => buf.toString('latin1', strtab + n, buf.indexOf(0, strtab + n)));
}

// ---------- archives ----------

function readZip(buf) {
    let eocd = buf.length - 22;
    while (eocd >= 0 && buf.readUInt32LE(eocd) !== 0x06054b50) eocd--;
    if (eocd < 0) throw new Error('not a zip file');
    let count = buf.readUInt16LE(eocd + 10), cd = buf.readUInt32LE(eocd + 16);
    if (cd === 0xffffffff || count === 0xffff) {
        const z64 = Number(buf.readBigUInt64LE(eocd - 20 + 8));
        count = Number(buf.readBigUInt64LE(z64 + 32));
        cd = Number(buf.readBigUInt64LE(z64 + 48));
    }
    const entries = [];
    for (let i = 0, p = cd; i < count; i++) {
        const nameLen = buf.readUInt16LE(p + 28), extraLen = buf.readUInt16LE(p + 30), commentLen = buf.readUInt16LE(p + 32);
        const e = {
            name: buf.toString('utf8', p + 46, p + 46 + nameLen),
            method: buf.readUInt16LE(p + 10),
            compressed: buf.readUInt32LE(p + 20),
            size: buf.readUInt32LE(p + 24),
            local: buf.readUInt32LE(p + 42),
        };
        // ZIP64 extra field: the 0xffffffff values follow in this order.
        for (let x = p + 46 + nameLen; x < p + 46 + nameLen + extraLen; x += 4 + buf.readUInt16LE(x + 2)) {
            if (buf.readUInt16LE(x) !== 1) continue;
            let f = x + 4;
            for (const key of ['size', 'compressed', 'local']) {
                if (e[key] === 0xffffffff) { e[key] = Number(buf.readBigUInt64LE(f)); f += 8; }
            }
        }
        entries.push(e);
        p += 46 + nameLen + extraLen + commentLen;
    }
    const read = e => {
        const start = e.local + 30 + buf.readUInt16LE(e.local + 26) + buf.readUInt16LE(e.local + 28);
        const raw = buf.subarray(start, start + e.compressed);
        if (e.method === 0) return raw;
        if (e.method === 8) return zlib.inflateRawSync(raw);
        throw new Error(`zip method ${e.method} not supported (${e.name})`);
    };
    return { entries, read };
}

function untar(buf) {
    const out = [];
    let longName, paxPath;
    for (let p = 0; p + 512 <= buf.length;) {
        const h = buf.subarray(p, p + 512);
        if (h.every(b => b === 0)) break;
        const str = (o, n) => h.toString('utf8', o, o + n).replace(/\0.*$/s, '');
        const size = parseInt(str(124, 12).trim() || '0', 8);
        const type = String.fromCharCode(h[156] || 48);
        const data = buf.subarray(p + 512, p + 512 + size);
        p += 512 + Math.ceil(size / 512) * 512;
        if (type === 'L') { longName = data.toString('utf8').replace(/\0.*$/s, ''); continue; }
        if (type === 'x') { paxPath = /\d+ path=([^\n]*)\n/.exec(data.toString('utf8'))?.[1]; continue; }
        const prefix = str(345, 155);
        const name = paxPath ?? longName ?? (prefix ? `${prefix}/${str(0, 100)}` : str(0, 100));
        longName = paxPath = undefined;
        if (type === '0' || type === '\0') out.push({ name, type: 'file', data });
        else if (type === '2') out.push({ name, type: 'symlink', link: str(157, 100) });
        else if (type === '1') out.push({ name, type: 'hardlink', link: str(157, 100) });
    }
    return out;
}

function tar(files) {
    const blocks = [];
    const mtime = Math.floor(Date.now() / 1000);
    for (const f of files) {
        const h = Buffer.alloc(512);
        const put = (o, n, s) => h.write(s, o, n, 'utf8');
        if (Buffer.byteLength(f.name) > 100) throw new Error('path too long for tar: ' + f.name);
        put(0, 100, f.name);
        put(100, 8, f.mode.toString(8).padStart(7, '0'));
        put(108, 8, '0000000');
        put(116, 8, '0000000');
        put(124, 12, f.data.length.toString(8).padStart(11, '0'));
        put(136, 12, mtime.toString(8).padStart(11, '0'));
        put(148, 8, '        ');
        h[156] = 48;
        put(257, 6, 'ustar');
        put(263, 2, '00');
        let sum = 0;
        for (const b of h) sum += b;
        put(148, 8, sum.toString(8).padStart(6, '0') + '\0 ');
        blocks.push(h, f.data, Buffer.alloc((512 - (f.data.length % 512)) % 512));
    }
    blocks.push(Buffer.alloc(1024));
    return Buffer.concat(blocks);
}

function notice(version, source, url, packages = []) {
    const text = [`PostgreSQL ${version} client tools (${EXES.join(', ')})`, `Source: ${source}`, url, '',
        'PostgreSQL is released under the PostgreSQL License; bundled libraries keep their own licenses.',
        ...(packages.length ? ['', 'Packages:', ...packages.map(p => '  ' + p)] : [])].join('\n') + '\n';
    return { name: 'NOTICE.txt', data: Buffer.from(text), mode: 0o644 };
}

async function download(url, name) {
    const target = path.join(cacheDir, name);
    if (fs.existsSync(target)) return target;
    console.log('Downloading ' + url);
    const res = await fetch(url);
    if (!res.ok) throw new Error(`${url}: HTTP ${res.status}`);
    await pipeline(Readable.fromWeb(res.body), fs.createWriteStream(target + '.part'));
    fs.renameSync(target + '.part', target);
    return target;
}
