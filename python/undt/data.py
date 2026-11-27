"""FMC 数据契约：rf (N_tx, N_rx, n_t)、采样率、时间窗起点，可附带探头 / 楔块 / 工件参数。HDF5 读写；
PaStudio 导出（.mat、.npy/.bin + .txt）用 load_pastudio（实现在 undt.pastudio）。

第 k 个采样的时刻为 t0 + k/fs（与 simulate_fmc 一致）。imaging 里的成像函数直接接受 FMCData，t0 自动生效。
meta["gain_db"]：采集增益（dB），undt.expcal 按它把不同增益的采集换到同一参考增益。
"""
import json
from dataclasses import dataclass, field, fields

import numpy as np

from .materials import Material
from .probe import CalibratedProbe, WedgeArray

_CLASSES = {c.__name__: c for c in (Material, WedgeArray, CalibratedProbe)}


@dataclass
class FMCData:
    rf: np.ndarray
    fs: float
    t0: float = 0.0
    probe: object = None
    wedge: object = None
    part: object = None
    meta: dict = field(default_factory=dict)

    @property
    def t(self):
        return self.t0 + np.arange(self.rf.shape[-1]) / self.fs


def unpack(rf, fs=None, t0=0.0):
    """FMCData 或裸数组 → (rf, fs, t0)。传 FMCData 时 fs、t0 以数据为准，显式给了不一致的值就报错。"""
    if not isinstance(rf, FMCData):
        return rf, fs, t0
    if fs not in (None, rf.fs) or t0 not in (0.0, rf.t0):
        raise ValueError(f"FMCData 自带 fs={rf.fs}, t0={rf.t0}，与传入的 fs={fs}, t0={t0} 不一致")
    return rf.rf, rf.fs, rf.t0


def save_h5(path, d):
    import h5py
    with h5py.File(path, "w") as h:
        h.create_dataset("rf", data=d.rf)
        h.attrs.update(fs=d.fs, t0=d.t0, meta=json.dumps(d.meta, ensure_ascii=False))
        for name in ("probe", "wedge", "part"):
            obj = getattr(d, name)
            if obj is None:
                continue
            g = h.create_group(name)
            g.attrs["__class__"] = type(obj).__name__
            for f in fields(obj):
                v = getattr(obj, f.name)
                if isinstance(v, np.ndarray):
                    g.create_dataset(f.name, data=v)
                elif v is not None:
                    g.attrs[f.name] = v


def load_h5(path):
    """未知类（如脚本里的探头子类）按 dict 返回，参数不丢。"""
    import h5py
    with h5py.File(path, "r") as h:
        kw = {}
        for name in ("probe", "wedge", "part"):
            if name not in h:
                continue
            g = h[name]
            vals = {k: (v.item() if isinstance(v, np.generic) else v) for k, v in g.attrs.items() if k != "__class__"}
            vals.update({k: g[k][()] for k in g})
            cls = _CLASSES.get(g.attrs["__class__"])
            kw[name] = cls(**vals) if cls else dict(vals, __class__=g.attrs["__class__"])
        return FMCData(h["rf"][()], float(h.attrs["fs"]), float(h.attrs["t0"]), meta=json.loads(h.attrs["meta"]), **kw)


def __getattr__(name):
    # pastudio 依赖本模块的 FMCData：用到时才导入，避免循环
    if name == "load_pastudio":
        from .pastudio import load_pastudio
        return load_pastudio
    raise AttributeError(f"module 'undt.data' has no attribute {name!r}")
