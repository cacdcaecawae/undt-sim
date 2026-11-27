"""命令行入口（协议见 docs/引擎接口协议.md）：
  python -m undt run job.json -o out_dir        单次：结果写进 out_dir/result.json + image.bin（+ ascan.bin），stdout 打印同一个 JSON
  python -m undt serve [-o out_dir] [--no-warmup] 常驻：stdin 每行一个作业 JSON，stdout 每行一个结果 JSON（先回一行 ready）；
                                                  结果文件写在 out_dir 下本进程独占的会话子目录里，退出时删除
退出码：run 成功 0、作业出错 1（result.json 里 ok = false 带错误信息）；serve 正常结束 0。stderr 固定 UTF-8。
"""
import argparse
import json
import sys
from pathlib import Path

from .engine import error_result, run, serve, write_result


def main(argv=None):
    if hasattr(sys.stderr, "reconfigure"):             # 日志编码不随控制台代码页（中文 Windows 重定向时是 GBK）变
        sys.stderr.reconfigure(encoding="utf-8", errors="backslashreplace")
    ap = argparse.ArgumentParser(prog="python -m undt", description="undt 半解析超声相控阵仿真引擎")
    sub = ap.add_subparsers(dest="cmd", required=True)
    r = sub.add_parser("run", help="单次计算一个作业 JSON 文件")
    r.add_argument("job")
    r.add_argument("-o", "--out", default="undt_out", help="输出目录（默认 ./undt_out）")
    s = sub.add_parser("serve", help="常驻模式，stdin/stdout 按行收发 JSON")
    s.add_argument("-o", "--out", default="undt_out", help="会话子目录的父目录，作业里的 out_dir 可覆盖")
    s.add_argument("--no-warmup", action="store_true", help="跳过启动时的 numba 预热（首个作业会慢）")
    a = ap.parse_args(argv)
    if a.cmd == "serve":
        proto = sys.stdout.buffer
        sys.stdout = sys.stderr                    # stdout 只留给协议行；库里任何 print 都改去 stderr
        serve(sys.stdin.buffer, proto, a.out, warm=not a.no_warmup)
        return 0
    job = None
    try:
        job = json.loads(Path(a.job).read_text(encoding="utf-8"))
        res = run(job, a.out)
    except Exception as exc:
        res = error_result(job, exc)
        write_result(a.out, res)
    print(json.dumps(res, ensure_ascii=True, allow_nan=False))
    return 0 if res["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())
