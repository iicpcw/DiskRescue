from pathlib import Path
import sys, io, struct, zlib, uuid, tempfile, types, contextlib, importlib.util
root=Path(__file__).resolve().parent.parent
sys.path.insert(0,str(root/"linux"))
if sys.platform=="win32":
    sys.modules["fcntl"]=types.SimpleNamespace(flock=lambda *_:None,LOCK_SH=1,LOCK_NB=2)
for impl in ("Used","Match"):
    mod="diskrescue_"+impl.lower()
    spec=importlib.util.spec_from_file_location(mod,root/("DiskRescue-"+impl+".py"))
    sys.modules[mod]=m=importlib.util.module_from_spec(spec)
    spec.loader.exec_module(m)
import diskrescue_linux as d
def generate(ss,fault=None):
    n=256
    result=bytearray(n*ss)
    result[510:512]=b"\x55\xaa"
    result[450]=0xee
    struct.pack_into("<II",result,454,1,n-1)
    disk=uuid.uuid4().bytes_le
    array=bytearray(16384)
    blocks=len(array)//ss
    part=uuid.uuid4().bytes_le
    struct.pack_into("<16s16sQQ",array,0,uuid.uuid4().bytes_le,part,40,90)
    struct.pack_into("<16s16sQQ",array,128,uuid.uuid4().bytes_le,part if fault=="duplicate" else uuid.uuid4().bytes_le,
                     90 if fault=="overlap" else 91,255 if fault=="outside" else 125)
    for current,other,start in ((1,n-1,2),(n-1,1,n-1-blocks)):
        if fault=="disagree" and current==n-1:
            array[60]=1
        result[ss*start:ss*(start+blocks)]=array
        hdr=struct.pack("<8sIIIIQQQQ16sQIII",b"EFI PART",65536,92,0,0,current,other,blocks+2,n-2-blocks,disk,start,128,128,zlib.crc32(array))
        result[current*ss:current*ss+92]=hdr
        struct.pack_into("<I",result,current*ss+16,zlib.crc32(hdr))
    if isinstance(fault,int):
        result[fault]^=1
    return result
with tempfile.TemporaryDirectory() as folder:
    source=Path(folder)/"test.raw"
    for sector in [512,4096]:
        for fault,expected in [(None,"主备表一致"),(510,"保护性 MBR"),(sector,"GPT 主表"),(sector*255,"GPT 备份表"),(sector*2,"条目校验失败"),(sector*255-1,"条目校验失败"),("overlap","重叠"),("outside","超界"),("duplicate","无效 UUID"),("disagree","不一致")]:
            data=generate(sector,fault)
            source.write_bytes(data)
            before=source.stat().st_mtime_ns
            sys.argv=["diskrescue","check-gpt",str(source),"--sector-size",str(sector)]
            result=io.StringIO()
            with contextlib.redirect_stdout(result),contextlib.redirect_stderr(result):
                status=d.main()
            assert status==(fault is not None) and expected in result.getvalue(),(status,fault,result.getvalue())
            if fault==sector: assert "GPT 备份表 · 表头及分区条目 CRC32 通过" in result.getvalue()
            assert before==source.stat().st_mtime_ns and data==source.read_bytes()
        disk=generate(sector)
        reader=d.packed_reader(io.BytesIO(disk[:sector*2]),sector,[(0,2)])
        try:
            d.gpt(len(disk),sector,lambda off,n:reader(off,n,True),lambda line:None)
        except d.Error as e: assert "未保存" in str(e)
        else: raise AssertionError("missing metadata accepted")
assert d.covered_lbas([(0,1),(34,41)]).endswith("0, 34-40")
assert d.parser().parse_args(["restore-auto","source.img","target"]).command=="restore-auto"
print("PASS: GPT 512/4096 byte checks, MBR, both headers, both arrays, overlaps, duplicate GUID, out of range, divergent valid CRCs, missing packed data, readonly data and timestamp, confirmation LBA range.")

from unittest.mock import patch
for operation in ("restore","restore-auto","restore-matched","restore-gpt","restore-sectors","clone-sectors"):
    fields=[operation,"source","target"]+ (["0"] if operation=="clone-sectors" else [])
    assert d.parser().parse_args(fields+["--target-diskseq","12"]).target_diskseq==12
    assert d.parser().parse_args(fields).target_diskseq is None
with tempfile.TemporaryDirectory() as folder:
    folder=Path(folder)
    seq=folder/"diskseq"
    path=folder/"device"
    with path.open("wb") as dev,patch.object(d.used,"sysfs_device",return_value=folder),patch.object(d.os,"fstat",return_value=types.SimpleNamespace(st_rdev=1)):
        path=types.SimpleNamespace(name="target",stat=lambda:types.SimpleNamespace(st_rdev=1))
        for val in (None,"not-numeric","13","0"):
            if val is not None: seq.write_text(val)
            try: d.authorized_target(dev,path,"test",0,"test",lambda *a: (_ for _ in ()).throw(AssertionError("prompt unexpectedly reached")),12)
            except d.Error: pass
            else: raise AssertionError("failed to block target")
        seq.write_text("12")
        d.authorized_target(dev,path,"test",0,"test",lambda *a:None,12)
        try: d.authorized_target(dev,path,"test",0,"test",lambda *a:seq.write_text("13"),12)
        except d.Error: pass
        else: raise AssertionError("swap during confirmation accepted")
print("PASS target-diskseq all commands, missing/invalid/mismatched IDs, valid ID and swap during confirmation.")


