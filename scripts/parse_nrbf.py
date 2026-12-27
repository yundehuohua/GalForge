import struct, sys, zlib

PRIM_SIZES = {1:1, 2:1, 3:0, 5:8, 6:2, 7:4, 8:8, 9:1, 10:4, 11:8, 12:8, 13:2, 14:4, 15:8}

class Ref:
    def __init__(self, id): self.id = id
    def __repr__(self): return f"Ref({self.id})"

class Reader:
    def __init__(self, data):
        self.d = data
        self.p = 0
        self.objects = {}
        self.libraries = {}
        self.class_meta = {}
        self.end_offset = None
        self.trace = []

    def byte(self):
        v = self.d[self.p]; self.p += 1; return v

    def int32(self):
        v = struct.unpack_from("<i", self.d, self.p)[0]; self.p += 4; return v

    def int64(self):
        v = struct.unpack_from("<q", self.d, self.p)[0]; self.p += 8; return v

    def string(self):
        length = 0; shift = 0
        while True:
            b = self.byte()
            length |= (b & 0x7f) << shift
            if not (b & 0x80): break
            shift += 7
        s = self.d[self.p:self.p+length].decode("utf-8", "replace")
        self.p += length
        return s

    def primitive(self, pt):
        if pt == 1:
            v = self.byte() != 0
        elif pt == 2:
            v = self.byte()
        elif pt == 3:
            # UTF-8 char
            b0 = self.byte()
            extra = 0 if b0 < 0x80 else 1 if b0 < 0xE0 else 2 if b0 < 0xF0 else 3
            self.p += extra; v = chr(b0)
        elif pt == 5:
            v = self.string()
        elif pt == 6:
            v = struct.unpack_from("<d", self.d, self.p)[0]; self.p += 8
        elif pt == 7:
            v = struct.unpack_from("<h", self.d, self.p)[0]; self.p += 2
        elif pt == 8:
            v = self.int32()
        elif pt == 9:
            v = self.int64()
        elif pt == 10:
            v = struct.unpack_from("<b", self.d, self.p)[0]; self.p += 1
        elif pt == 11:
            v = struct.unpack_from("<f", self.d, self.p)[0]; self.p += 4
        elif pt == 12:
            v = self.int64()
        elif pt == 13:
            v = self.int64()
        elif pt == 14:
            v = struct.unpack_from("<H", self.d, self.p)[0]; self.p += 2
        elif pt == 15:
            v = struct.unpack_from("<I", self.d, self.p)[0]; self.p += 4
        elif pt == 16:
            v = struct.unpack_from("<Q", self.d, self.p)[0]; self.p += 8
        elif pt == 17:
            v = None
        elif pt == 18:
            v = self.string()
        else:
            raise ValueError(f"unknown primitive {pt} at {self.p}")
        return v

    def class_info(self):
        oid = self.int32()
        name = self.string()
        count = self.int32()
        if not 0 <= count < 10000: raise ValueError(f"bad member count {count} at {self.p}")
        names = [self.string() for _ in range(count)]
        return {"id": oid, "name": name, "members": names}

    def member_type_info(self, count):
        types = [self.byte() for _ in range(count)]
        info = []
        for t in types:
            if t == 0 or t == 7:
                info.append(self.byte())
            elif t == 3:
                info.append(self.string())
            elif t == 4:
                info.append((self.string(), self.int32()))
            else:
                info.append(None)
        return types, info

    def value(self, t, info=None):
        if t == 0:
            return self.primitive(info)
        if t == 1:
            return self.record()
        if t in (2, 3, 4, 5, 6, 7):
            return self.record()
        raise ValueError(f"bad member type {t} at {self.p}")

    def data_value(self, t, info):
        # Used for BinaryArray additional info / members: t is BinaryTypeEnum
        if t == 0:
            return self.primitive(info)
        if t == 1:
            return self.record()
        if t == 2:
            return self.record()
        if t == 3:
            return self.record()
        if t == 4:
            return self.record()
        if t == 5:
            return self.record()
        if t == 6:
            return self.record()
        if t == 7:
            return self.record()
        raise ValueError(f"bad data type {t}")

    def record(self):
        p0 = self.p
        rt = self.byte()
        self.trace.append((p0, rt))
        if len(self.trace) > 40: self.trace.pop(0)
        if rt == 0:
            self.int32(); self.int32(); self.int32(); self.int32()
            return {"__header__": True}
        if rt == 1:
            oid = self.int32(); mid = self.int32()
            meta = self.class_meta[mid]
            obj = self.read_members(oid, meta)
            return obj
        if rt == 2:
            ci = self.class_info()
            obj = self.read_members(ci["id"], {"types": None, "info": None, **ci})
            self.class_meta[ci["id"]] = ci
            return obj
        if rt == 3:
            ci = self.class_info(); lib = self.int32()
            self.class_meta[ci["id"]] = {**ci, "types": None, "info": None, "lib": lib}
            obj = self.read_members(ci["id"], self.class_meta[ci["id"]])
            return obj
        if rt == 4:
            ci = self.class_info()
            types, info = self.member_type_info(len(ci["members"]))
            self.class_meta[ci["id"]] = {**ci, "types": types, "info": info}
            return self.read_members(ci["id"], self.class_meta[ci["id"]])
        if rt == 5:
            ci = self.class_info()
            types, info = self.member_type_info(len(ci["members"]))
            lib = self.int32()
            self.class_meta[ci["id"]] = {**ci, "types": types, "info": info, "lib": lib}
            return self.read_members(ci["id"], self.class_meta[ci["id"]])
        if rt == 6:
            oid = self.int32(); s = self.string()
            self.objects[oid] = s
            return s
        if rt == 7:
            oid = self.int32(); atype = self.byte(); rank = self.int32()
            lengths = [self.int32() for _ in range(rank)]
            if atype in (3, 4, 5):
                lower = [self.int32() for _ in range(rank)]
            bt = self.byte()
            extra = None
            if bt == 0 or bt == 7:
                extra = self.byte()
            elif bt == 3:
                extra = self.string()
            elif bt == 4:
                extra = (self.string(), self.int32())
            total = 1
            for l in lengths: total *= l
            items = []
            if bt == 0 or bt == 7:
                for _ in range(total):
                    items.append(self.data_value(bt, extra))
            elif bt == 1:
                for _ in range(total):
                    items.append(self.data_value(bt, None))
            else:
                for _ in range(total):
                    items.append(self.data_value(bt, extra))
            arr = {"__array__": items, "lengths": lengths, "type": bt, "id": oid}
            self.objects[oid] = arr
            return arr
        if rt == 8:
            pt = self.byte()
            return self.primitive(pt)
        if rt == 9:
            return Ref(self.int32())
        if rt == 10:
            return None
        if rt == 11:
            self.end_offset = self.p
            return None
        if rt == 12:
            libid = self.int32(); name = self.string()
            self.libraries[libid] = name
            return {"__library__": libid}
        if rt == 13:
            n = self.byte()
            return [None] * n
        if rt == 14:
            n = self.int32()
            return [None] * n
        if rt == 15:
            oid = self.int32(); length = self.int32(); pt = self.byte()
            arr = {"__array__": [self.primitive(pt) for _ in range(length)], "lengths": [length], "type": pt, "id": oid}
            self.objects[oid] = arr
            return arr
        if rt == 16:
            oid = self.int32(); length = self.int32()
            arr = {"__array__": [self.record() for _ in range(length)], "lengths": [length], "type": 2, "id": oid}
            self.objects[oid] = arr
            return arr
        if rt == 17:
            oid = self.int32(); length = self.int32()
            arr = {"__array__": [self.record() for _ in range(length)], "lengths": [length], "type": 1, "id": oid}
            self.objects[oid] = arr
            return arr
        raise ValueError(f"unknown record type {rt} at {p0} (abs {p0}) trace={self.trace[-15:]}")

    def read_members(self, oid, meta):
        obj = {"__type__": meta["name"], "__id__": oid}
        if meta.get("types") is None:
            # ClassWithMembers: values are raw records
            for name in meta["members"]:
                obj[name] = self.record()
        else:
            for name, t, info in zip(meta["members"], meta["types"], meta["info"]):
                v = self.value(t, info)
                obj[name] = v
        self.objects[oid] = obj
        return obj

def resolve(o, depth=0, seen=None):
    if seen is None: seen = set()
    if isinstance(o, Ref):
        if o.id not in obj_by_id: return o
        return resolve(obj_by_id[o.id], depth+1, seen)
    if isinstance(o, dict):
        if id(o) in seen: return o
        seen.add(id(o))
        return {k: resolve(v, depth+1, seen) for k, v in o.items() if k not in ("__id__",)}
    if isinstance(o, list):
        return [resolve(v, depth+1, seen) for v in o]
    return o

if __name__ == "__main__":
    path = sys.argv[1]
    b = open(path, "rb").read()
    d = zlib.decompress(b[12:])
    r = Reader(d)
    root = None
    while r.p < len(d) and r.end_offset is None:
        start = r.p
        rec = r.record()
        if isinstance(rec, dict) and "__type__" in rec and root is None:
            root = rec
        if r.p <= start:
            raise ValueError("no progress")
    obj_by_id = r.objects
    print("end", r.end_offset, "of", len(d), "objects", len(r.objects))
    print("root type", root.get("__type__"), "version", root.get("Version"))
    for k, v in root.items():
        if k.startswith("__"): continue
        print(k, type(v).__name__, (v.get("__type__") if isinstance(v, dict) else len(v) if isinstance(v, list) else v))
    sm = root.get("SchemeMap")
    gm = root.get("GameMap")
    print("scheme keys", list(sm.keys())[:20] if isinstance(sm, dict) else None)
    print("game map size", len(gm) if gm else 0)
    if gm:
        for k, v in gm.items():
            if isinstance(k, str) and ("nine" in k.lower() or "haruiro" in k.lower() or "kokonotsu" in k.lower()):
                print("GAME", repr(k), "->", repr(v))
