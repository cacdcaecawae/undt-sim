// 主机与设备共用的按值核参数。Z 既表示交错复数，又表示平面坐标 (x,z)。
#pragma once
namespace device {
struct Z {
    double x, y;
};
struct Scatter {
    Z* X;
    const Z *V, *ei, *es, *Ea, *Eb, *G, *dG;
    const double *R, *f, *sk;
    int N, nf, na, nb, pa[3], pb[3], same, line, npu;
    double weight;
};
struct Kirch {
    const Z *M, *pre, *tips, *ptd;
    const double *psi, *chi, *d2;
    const int* m;
    int runs, ntip;
    double tip_phase;
};
struct Series {
    const Z *coeff, *fac;
    const int* orders;
};
} // namespace device
