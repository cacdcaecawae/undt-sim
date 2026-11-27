// 固定线程池（C++17 std::thread，不用 OpenMP 以免依赖 vcomp140.dll）。线程数 = 硬件线程数（调用线程也干活）。
#include "undt_core.h"

#include <algorithm>
#include <condition_variable>
#include <deque>
#include <mutex>
#include <thread>

namespace undt {
namespace {

struct Job {
    const std::function<void(int64_t, int64_t)>* fn = nullptr;
    int64_t n = 0, nch = 0;
    CancelFlag cancel = nullptr;
    std::atomic<int64_t> next{0};
    std::atomic<bool> failed{false};
    int active = 0;                      // 正在执行本作业的工人数（受 Pool::mu 保护）
    std::mutex emu;
    std::exception_ptr err;
    bool exhausted() const { return next.load() >= nch; }
    void work() {
        for (int64_t c; (c = next.fetch_add(1)) < nch;) {
            if (failed.load(std::memory_order_relaxed) || cancelled(cancel)) continue;
            try {
                (*fn)(n * c / nch, n * (c + 1) / nch);
            } catch (...) {
                std::lock_guard<std::mutex> g(emu);
                if (!err) err = std::current_exception();
                failed = true;
            }
        }
    }
};

struct Pool {
    std::mutex mu;
    std::condition_variable cv, idle;
    std::deque<Job*> q;
    std::vector<std::thread> th;
    explicit Pool(int nw) {
        for (int i = 0; i < nw; ++i) th.emplace_back([this] { loop(); });
    }
    void loop() {
        std::unique_lock<std::mutex> lk(mu);
        for (;;) {
            cv.wait(lk, [this] { return !q.empty(); });
            Job* j = q.front();
            if (j->exhausted()) {
                q.pop_front();
                continue;
            }
            ++j->active;
            lk.unlock();
            j->work();
            lk.lock();
            if (!q.empty() && q.front() == j) q.pop_front();
            if (--j->active == 0) idle.notify_all();
        }
    }
};

// 故意不析构：进程退出时工人线程已被系统结束，静态析构里 join 会死锁
Pool& pool() {
    static Pool* p = new Pool(std::max(0, (int)std::thread::hardware_concurrency() - 1));
    return *p;
}

}  // namespace

int n_threads() { return (int)pool().th.size() + 1; }

void parallel_for(int64_t n, const std::function<void(int64_t, int64_t)>& fn, CancelFlag cancel, int64_t min_chunk) {
    if (n <= 0) return;
    check(cancel);
    Pool& P = pool();
    int64_t nt = (int64_t)P.th.size() + 1;
    int64_t nch = std::min<int64_t>((n + min_chunk - 1) / std::max<int64_t>(min_chunk, 1), nt * 4);
    if (nch <= 1 || nt == 1) {
        fn(0, n);
        check(cancel);
        return;
    }
    Job j;
    j.fn = &fn;
    j.n = n;
    j.nch = nch;
    j.cancel = cancel;
    {
        std::lock_guard<std::mutex> g(P.mu);
        P.q.push_back(&j);
    }
    P.cv.notify_all();
    j.work();
    {
        std::unique_lock<std::mutex> lk(P.mu);
        auto it = std::find(P.q.begin(), P.q.end(), &j);
        if (it != P.q.end()) P.q.erase(it);
        P.idle.wait(lk, [&] { return j.active == 0; });
    }
    if (j.err) std::rethrow_exception(j.err);
    check(cancel);
}

}  // namespace undt
