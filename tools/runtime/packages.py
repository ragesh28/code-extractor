import importlib.util
import json
import pathlib
import re
import sys
import zlib


MAX_FILE = 512 * 1024 * 1024
MAX_BYTES = 1024 * 1024 * 1024
MAX_FILES = 15000


def destination(root, name):
    parts = name.replace("\\", "/").split("/")
    reserved = r"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])\s*(?:\.|$)"
    if any(not part or part.endswith((".", " ")) or re.search(r'[<>:"|?*\x00-\x1f]', part)
           or re.match(reserved, part, re.I) for part in parts):
        raise ValueError("Invalid archive member path")
    return root.joinpath(*parts)


def pe_resources(source, root):
    import pefile

    with pefile.PE(source, fast_load=True) as pe:
        pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY["IMAGE_DIRECTORY_ENTRY_RESOURCE"]])
        table = getattr(pe, "DIRECTORY_ENTRY_RESOURCE", None)
        if not table:
            return
        for kind in table.entries:
            if kind.id != pefile.RESOURCE_TYPE["RT_RCDATA"]:
                continue
            headers = {}
            files = []
            for member in kind.directory.entries[:MAX_FILES]:
                name = str(member.name) if member.name is not None else f"resource-{member.id}"
                for locale in member.directory.entries[:1]:
                    ref = locale.data.struct
                    if ref.Size > MAX_FILE:
                        continue
                    if ref.Size <= 4096 and name.startswith("HDR_"):
                        raw = pe.get_data(ref.OffsetToData, ref.Size)
                        fields = re.findall(rb"[\x20-\x7e]{4,}", raw)
                        if len(fields) >= 2 and re.fullmatch(rb"BIN_\d+", fields[0]):
                            headers[fields[0].decode()] = fields[1].decode()
                    else:
                        files.append((name, ref))
            total = 0
            for name, ref in files:
                magic = pe.get_data(ref.OffsetToData, min(ref.Size, 8))
                suffix = {
                    b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1": ".msi",
                    b"MSCF": ".cab", b"7z\xbc\xaf": ".7z", b"PK\x03\x04": ".zip",
                }
                extension = next((ext for prefix, ext in suffix.items() if magic.startswith(prefix)), None)
                if extension is None or total + ref.Size > MAX_BYTES:
                    continue
                advertised = headers.get(name, name)
                if not advertised.lower().endswith(extension):
                    advertised += extension
                try:
                    output = destination(root, advertised)
                    if output.parent != root:
                        continue
                except ValueError:
                    continue
                data = pe.get_data(ref.OffsetToData, ref.Size)
                if len(data) != ref.Size:
                    continue
                root.mkdir(parents=True, exist_ok=True)
                try:
                    with output.open("xb") as stream:
                        stream.write(data)
                except FileExistsError:
                    continue
                total += len(data)


def pyinstaller(source, root, extractor):
    spec = importlib.util.spec_from_file_location("pyinstxtractor", extractor)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    archive = module.PyInstArchive(source)
    if not archive.open():
        return
    try:
        if not archive.checkFile() or not archive.getCArchiveInfo():
            return
        if not 0 < archive.tableOfContentsSize <= 8 * 1024 * 1024:
            raise ValueError("PyInstaller table of contents exceeds the workspace limit")
        archive.parseTOC()
        total = 0
        count = 0
        for entry in archive.tocList:
            size = entry.uncmprsdDataSize
            if (entry.typeCmprsData in (b"d", b"o") or count >= MAX_FILES or size > MAX_FILE
                    or total + size > MAX_BYTES or entry.position < 0
                    or entry.cmprsdDataSize > MAX_FILE or entry.position + entry.cmprsdDataSize > archive.fileSize):
                continue
            filename = entry.name + (".marshal" if entry.typeCmprsData in (b"s", b"m", b"M") else "")
            try:
                output = destination(root, filename)
            except ValueError:
                continue
            archive.fPtr.seek(entry.position)
            data = archive.fPtr.read(entry.cmprsdDataSize)
            if entry.cmprsFlag == 1:
                decoder = zlib.decompressobj()
                try:
                    data = decoder.decompress(data, size + 1)
                except zlib.error:
                    continue
                if not decoder.eof:
                    continue
            if len(data) != size:
                continue
            output.parent.mkdir(parents=True, exist_ok=True)
            try:
                with output.open("xb") as stream:
                    stream.write(data)
            except FileExistsError:
                continue
            count += 1
            total += size
        print(json.dumps({"count": count, "bytes": total, "python_version": f"{archive.pymaj}.{archive.pymin}"}))
    finally:
        archive.close()


if __name__ == "__main__":
    action, source_path, output_path, *arguments = sys.argv[1:]
    if action == "pe":
        pe_resources(source_path, pathlib.Path(output_path))
    elif action == "pyinstaller":
        pyinstaller(source_path, pathlib.Path(output_path), arguments[0])
