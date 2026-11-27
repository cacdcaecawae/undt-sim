"""undt：基于解析/半解析模型的超声相控阵仿真与成像原型（2D）。

模块链：materials/probe（参数）→ physics（声线、界面、声束）→ scatter（缺陷）
        → forward（FMC 正演 + 衰减 + 噪声）→ imaging（S 扫 / SAFT / TFM / PWI / CF / SCF）
"""
