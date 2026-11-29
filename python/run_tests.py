"""默认测试集（parity 除外）分两个进程同时跑：单进程 16–19 s（2026-11-29 实测 17.8 s，后台有负载时 24 s），超了 AGENTS.md 的 15 s。

按测试文件分组：模块级的标定夹具（test_calib_v2 的 blocks、test_exp_calib 的 lab）各只在一个进程里建一次。第一组是 FIRST 里的文件，
第二组是其余全部文件（--ignore 掉第一组），新加的测试文件自动落进第二组。父进程同时把默认集合只收集一遍：两组实际收集到的测试 ID
合起来必须正好等于它、互不重复，否则失败——新文件不会悄悄掉出去。不用 pytest-xdist（不加依赖）。
  cd python && ..\\.venv\\Scripts\\python.exe run_tests.py [pytest 参数]      build.bat py -q（test.bat py）走这里；参数里不能带测试路径。
"""
import contextlib
import io
import os
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import pytest

# 按 --durations 实测分（2026-11-29，单进程各文件合计）：engine 3.9 + flaws 2.3 + calib_v2 1.4 + core 0.7 = 8.3 s；其余 8.1 s
FIRST = ["tests/test_engine.py", "tests/test_flaws.py", "tests/test_calib_v2.py", "tests/test_core.py"]


class _Ids:
    """收集完（-m / -k 筛过之后）把测试 ID 一行一个写进 out。"""

    def __init__(self, out):
        self.out = out

    def pytest_collection_finish(self, session):
        Path(self.out).write_text("\n".join(i.nodeid for i in session.items), encoding="utf-8")


def main(argv):
    if argv[:1] == ["--ids"]:                          # 子进程：照常跑 pytest，顺便记下收集到的 ID
        return pytest.main(argv[2:], plugins=[_Ids(argv[1])])
    os.chdir(Path(__file__).resolve().parent)
    t = time.perf_counter()
    with tempfile.TemporaryDirectory(prefix="undt_pytest_") as d:
        d, groups, procs = Path(d), dict(a=FIRST, b=[f"--ignore={f}" for f in FIRST]), {}
        env = dict(os.environ, PYTHONIOENCODING="utf-8")   # 日志按 UTF-8 写，下面原样转给控制台
        for k, g in groups.items():
            with open(d / f"{k}.log", "wb") as log:
                procs[k] = subprocess.Popen([sys.executable, __file__, "--ids", str(d / k), *argv, *g], stdout=log, stderr=subprocess.STDOUT, env=env)
        with contextlib.redirect_stdout(io.StringIO()):   # 两组跑着，父进程顺手收集（列表不打印）
            pytest.main(["--collect-only", "-p", "no:cacheprovider", *argv], plugins=[_Ids(d / "all")])
        codes = {k: p.wait() for k, p in procs.items()}
        wall = time.perf_counter() - t
        ids = {k: set((d / k).read_text(encoding="utf-8").split("\n")) - {""} if (d / k).exists() else set() for k in ("a", "b", "all")}
        for k in groups:
            print((d / f"{k}.log").read_text(encoding="utf-8", errors="replace"), end="", flush=True)
    a, b, full = ids["a"], ids["b"], ids["all"]
    bad = [f"{what}：{sorted(x)[:5]}{' …' if len(x) > 5 else ''}" for what, x in (("默认集合里有、两组都没跑", full - a - b),
                                                                             ("两组跑了、默认集合里没有", (a | b) - full), ("两组都跑了", a & b)) if x]
    print(f"run_tests：两组 {len(a)} + {len(b)} 个，默认集合 {len(full)} 个；墙钟 {wall:.1f} s；退出码 {codes}")
    for x in bad:
        print(f"run_tests：分组和默认集合对不上——{x}")
    if bad or not full:
        return 1
    return next((c for c in codes.values() if c not in (0, 5)), 0)   # 5 = 这一组没有测试（被 -m / -k 筛空），只要并集对得上就不算错


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
