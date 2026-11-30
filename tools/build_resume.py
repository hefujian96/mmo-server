# -*- coding: utf-8 -*-
"""生成优化后的简历 docx。"""
from docx import Document
from docx.shared import Pt, Cm, RGBColor
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.oxml.ns import qn
from docx.oxml import OxmlElement

CN_FONT = "微软雅黑"
DARK = RGBColor(0x1A, 0x1A, 0x1A)
GRAY = RGBColor(0x59, 0x59, 0x59)
ACCENT = RGBColor(0x1F, 0x4E, 0x79)


def set_run(run, size=10.5, bold=False, color=DARK, font=CN_FONT):
    run.font.name = font
    run.font.size = Pt(size)
    run.font.bold = bold
    run.font.color.rgb = color
    rPr = run._element.get_or_add_rPr()
    rFonts = rPr.find(qn("w:rFonts"))
    if rFonts is None:
        rFonts = OxmlElement("w:rFonts")
        rPr.append(rFonts)
    rFonts.set(qn("w:ascii"), font)
    rFonts.set(qn("w:hAnsi"), font)
    rFonts.set(qn("w:eastAsia"), font)


def bottom_border(paragraph, color="1F4E79", sz="8"):
    pPr = paragraph._p.get_or_add_pPr()
    pbdr = OxmlElement("w:pBdr")
    bottom = OxmlElement("w:bottom")
    bottom.set(qn("w:val"), "single")
    bottom.set(qn("w:sz"), sz)
    bottom.set(qn("w:space"), "2")
    bottom.set(qn("w:color"), color)
    pbdr.append(bottom)
    pPr.append(pbdr)


def section(doc, title):
    p = doc.add_paragraph()
    p.paragraph_format.space_before = Pt(8)
    p.paragraph_format.space_after = Pt(5)
    p.paragraph_format.keep_with_next = True
    set_run(p.add_run(title), size=12, bold=True, color=ACCENT)
    bottom_border(p)
    return p


def para(doc, text, size=10.5, bold=False, color=DARK, space_after=2, indent=0):
    p = doc.add_paragraph()
    pf = p.paragraph_format
    pf.space_before = Pt(0)
    pf.space_after = Pt(space_after)
    pf.line_spacing = 1.15
    if indent:
        pf.left_indent = Cm(indent)
    set_run(p.add_run(text), size=size, bold=bold, color=color)
    return p


def rich_para(doc, parts, size=10.5, space_after=2, indent=0):
    """parts: [(text, bold, color)]"""
    p = doc.add_paragraph()
    pf = p.paragraph_format
    pf.space_before = Pt(0)
    pf.space_after = Pt(space_after)
    pf.line_spacing = 1.15
    if indent:
        pf.left_indent = Cm(indent)
    for text, bold, color in parts:
        set_run(p.add_run(text), size=size, bold=bold, color=color)
    return p


def bullet(doc, text, bold_prefix=None):
    p = doc.add_paragraph(style="List Bullet")
    pf = p.paragraph_format
    pf.space_before = Pt(0)
    pf.space_after = Pt(2)
    pf.line_spacing = 1.1
    pf.left_indent = Cm(0.6)
    pf.first_line_indent = Cm(-0.35)
    if bold_prefix:
        set_run(p.add_run(bold_prefix), size=10.5, bold=True, color=DARK)
    set_run(p.add_run(text), size=10.5, color=DARK)
    return p


def job(doc, company, title, meta):
    rich_para(
        doc,
        [(company, True, DARK), ("    " + title, False, DARK)],
        size=11,
        space_after=1,
    ).paragraph_format.keep_with_next = True
    para(doc, meta, size=9.5, color=GRAY, space_after=4).paragraph_format.keep_with_next = True


doc = Document()

# 页面设置
sec = doc.sections[0]
sec.top_margin = Cm(1.15)
sec.bottom_margin = Cm(1.15)
sec.left_margin = Cm(1.8)
sec.right_margin = Cm(1.8)

# 默认样式
normal = doc.styles["Normal"]
normal.font.name = CN_FONT
normal.font.size = Pt(10.5)
normal.element.rPr.rFonts.set(qn("w:eastAsia"), CN_FONT)

# ---------------- 抬头 ----------------
p = doc.add_paragraph()
p.paragraph_format.space_after = Pt(2)
set_run(p.add_run("何富健"), size=22, bold=True, color=DARK)

p = doc.add_paragraph()
p.paragraph_format.space_after = Pt(2)
set_run(p.add_run("游戏服务端研发工程师"), size=12.5, bold=True, color=ACCENT)
set_run(p.add_run("    |    8 年经验    |    海南三亚"), size=10.5, color=GRAY)

p = doc.add_paragraph()
p.paragraph_format.space_after = Pt(2)
set_run(p.add_run("电话 136-7785-3291    邮箱 longjen_7040@qq.com    博客 CSDN 小何_hfj"), size=10, color=GRAY)

p = doc.add_paragraph()
p.paragraph_format.space_after = Pt(0)
set_run(p.add_run("求职意向：游戏服务端研发工程师 / 服务端主程"), size=10.5, bold=True, color=DARK)

# ---------------- 核心优势 ----------------
section(doc, "核心优势")

bullet(doc, "，覆盖 SLG、国风 RPG、H5 卡牌与 MMO 四类；在 Skynet、网易 mos 和自研框架上都交付过完整版本。",
       bold_prefix="8 年游戏服务端开发")
bullet(doc, "，覆盖网关、登录鉴权、系统、逻辑、数据库全链路；按进程拆分职责、配置驱动分区编排，设计目标单区万人同时在线。",
       bold_prefix="主导一套 C# 分布式 MMO 框架的落地")
bullet(doc, "：同一套玩法逻辑先后在 Windows IOCP、C++11 + Lua（libuv + tolua++）、C# .NET 上落地。",
       bold_prefix="完整经历过服务端技术栈的三代演进")
bullet(doc, "：AOI、状态同步与帧同步、A*/NavMesh/RVO、技能与 Buff 时间轴、副本实例化与占座。",
       bold_prefix="熟悉 MMO 核心机制")
bullet(doc, "：网关按 IP 与连接限流防刷、数据库访问收敛到独立服务、断线重进复用房间、分区分线容量规划与压测定位。",
       bold_prefix="有稳定性与性能治理经验")

# ---------------- 技术能力 ----------------
section(doc, "技术能力")

rich_para(doc, [("语言：", True, DARK), ("C#、C++11、Lua、Python", False, DARK)], indent=0.2, space_after=5)
rich_para(doc, [("网络与协议：", True, DARK),
                ("TCP/UDP、HTTP、WebSocket；IOCP、Epoll、libuv；Protobuf；自定义二进制包头", False, DARK)],
          indent=0.2, space_after=5)
rich_para(doc, [("分布式架构：", True, DARK),
                ("网关路由与粘性会话、进程职责拆分、单进程多线程与网关式多进程的形态取舍、限流防刷", False, DARK)],
          indent=0.2, space_after=5)
rich_para(doc, [("游戏核心系统：", True, DARK),
                ("AOI、状态同步、帧同步、A*/NavMesh/RVO、ECS、技能与 Buff 时间轴", False, DARK)],
          indent=0.2, space_after=5)
rich_para(doc, [("数据与存储：", True, DARK),
                ("MySQL（落库、连接收敛）、Redis（缓存、排行）、基于跳表 + Lua C API 的自研排行服务", False, DARK)],
          indent=0.2, space_after=5)
rich_para(doc, [("工程效率：", True, DARK),
                ("配置表与协议代码生成、注解 + 反射驱动业务、Cursor 项目规则 + Agent Skill 约束 AI 编码", False, DARK)],
          indent=0.2, space_after=5)

# ---------------- 工作经历 ----------------
section(doc, "工作经历")

job(doc, "海南芯位科技有限公司", "游戏服务端研发工程师",
    "2022.12 – 2026.05    海南    MMO    自研 C# 分布式框架")

para(doc, "框架与该链路上的主要业务逻辑由本人编写。服务端从原生 Windows IOCP、C++/Lua 一路演进到当前 C# 进程模型，"
          "覆盖网关、登录鉴权、系统、逻辑、数据库全链路。",
     size=10, color=GRAY, space_after=4)

bullet(doc, "网关只做转发；登录与系统合并为一个进程（可拆分）；逻辑服只跑帧循环、不启动系统线程；"
            "数据库服独占 MySQL 连接，其余进程不直连数据库。一个进程加载哪些逻辑实例由该机器配置决定，支持按区灵活编排。",
       bold_prefix="按职责拆分进程：")
bullet(doc, "设计 14 字节包头（模块 / 命令 / 玩家标记 / 逻辑服实例），模块高字节写入目标机器号。"
            "进服成功时记录该玩家所属逻辑机，后续玩法包与断线退出一律回送原机器，避免被后续系统包改写路由；未知机器号直接丢弃。",
       bold_prefix="网关路由：")
bullet(doc, "未登录仅放行注册、游客登录、账号登录、令牌登录四类；登录后每条连接限 60 包/秒；"
            "注册与登录按 IP 限次，同账号连续失败临时锁定；业务协议使用 Protobuf，传输由明文升级为密文。",
       bold_prefix="连接安全与限流：")
bullet(doc, "进入副本采用「目标实例占座 → 入队 → 进房」三段式，断线重进沿用已有房间不重复占座；"
            "实例类型覆盖普通房间、帧同步房间、二维野外、RVO 开放世界，每个副本房间独立加载地图与 RVO 模拟。",
       bold_prefix="副本与实例管理：")
bullet(doc, "整体采用 ECS；任务、背包、邮件、技能、Buff 等功能按注解 + 反射分类型实现；"
            "技能与 Buff 用时间轴绑定同名处理函数、配置表生成 C# 配置类，支撑多段命中、按层数跳伤、削减防御等效果。",
       bold_prefix="业务开发模式：")
bullet(doc, "该框架由上一代 C++11 + Lua5.3 帧同步框架演进而来（libuv 作网络底层、tolua++ 做 C++ 与 Lua 互调）。"
            "本人实现 mysql、redis、services、session、timer、protobuf 及网络底层等 C++ 导出模块，"
            "支持纯 C++、纯 Lua 与混合三种开发形态。",
       bold_prefix="从 C++/Lua 到 C# 的框架演进：")
bullet(doc, "用 Cursor 的项目规则与 Agent Skill 约束编码规范、逻辑服线程约束与技能时间轴绑定流程，"
            "把「新增技能 / Buff」沉淀为可复用的生成流程。",
       bold_prefix="AI 辅助工程化：")

job(doc, "网易游戏", "游戏服务端研发工程师",
    "2021.07 – 2022.08    项目 W5    H5 回合制卡牌    框架：网易 mos")
bullet(doc, "在 mos 框架上实现建筑、角色与角色技能系统，技能结算全部放在服务端，保证客户端不可篡改。")
bullet(doc, "使用白鹭引擎补齐部分客户端 UI，缩短协议与表现层的联调周期。")

job(doc, "海南九悦互娱有限公司广州分公司", "游戏服务端研发工程师",
    "2019.12 – 2021.07    广州    九州八荒录    国风 RPG    框架：Skynet")
bullet(doc, "负责任务、抽卡、活动、副本、排行榜及运营后台接口。")
bullet(doc, "排行榜没有直接拼装 Redis 命令，而是抽取跳表数据结构、用 Lua C API 实现独立的排行服务，避免排行热点集中到单个 Redis 实例。")

job(doc, "广州泰逢信息科技有限公司", "游戏服务端研发工程师",
    "2018.01 – 2019.11    广州    碧空战纪    SLG    框架：Skynet")
bullet(doc, "按版本交付成就、邮件、聊天、活动、签到、公会等成长系统。")
bullet(doc, "承接已上线项目的线上问题定位与后续迭代，并开发运营后台功能。")
bullet(doc, "获团队年度优秀员工。")

# ---------------- 教育背景 ----------------
section(doc, "教育背景")
rich_para(doc, [("广西师范大学", True, DARK), ("    电子信息工程    本科    2014.09 – 2018.06", False, DARK)])
para(doc, "英语四级；在校获优秀班干部。", size=10, color=GRAY, space_after=0)

out = r"D:\HuaweiMoveData\Users\hefujian\Desktop\网关模式分区部署服务端\何富健-简历-优化版.docx"
doc.save(out)
print("saved")
