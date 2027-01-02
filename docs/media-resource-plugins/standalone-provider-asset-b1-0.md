# B1.0 独立海报 PNG 最小安全子集与合成验收

候选产品及测试 commit `4ba06569a1c23bc095e292a0c7e42699918fedf8` / tree `e7e44197b4f5ed1d5157c75532e71318f2df1dda`；基准 a2cb77a；main 20017eb 不变。仅内部纯 managed 内存验证器及合成夹具，没有注册 DI、API、provider、真实图片、数据库、路径、角色、权限或网络动作。

- 仅接收精确 image/png、8-bit RGB/RGBA、非交错、标准压缩/过滤方式，限输入及 canonical 输出 2MiB，边长1024，像素1048576，解码含每行 filter byte 总计 4MiB，chunk≤256，DEFLATE block≤1024，单调时钟5秒及取消。RGBA 1024×1024 因包含过滤字节而超预算拒绝。不是通用 PNG 解码许可。
- 严格签名、IHDR、连续非空 IDAT、终止 IEND，只允许这三类 chunk；每 chunk CRC，拒 ancillary/metadata/APNG/未知、原始尾部。一体 managed RFC1951 bit reader 实际展开 stored/fixed/dynamic、验证 canonical Huffman 树及完整长度/距离/window/保留码/终止/零填充，拒尾随数据和第二 zlib 流，Adler 及精确输出长度；严格零填充和完整树子集可以拒合法的其他编码。实际重构 filter 0–4 像素。BCL ZLibStream 仅压缩已清洁内部像素行，输出最小三 chunk/filter0，受限内存，返回原输入 SHA256 与 canonical SHA256；不保留原字节。后续资产写入需要对自己控制的不可变缓冲进行再验证。
- 五个纯合成测试：RGB/RGBA 各过滤器真实像素与独立 BCL 读取 canonical 双摘要；stored/fixed LZ overlap/dynamic Huffman 及 BCL 压缩多样数据交叉；错误 MIME/CRC/metadata/APNG/chunk/尾部；zlib 截断/Adler/多流/超输出/坏 filter；维度/大小/时间预算及取消。无真实图或外部请求。未做广义 PNG/任意输入 fuzz 安全证明。
- 第一次 Release 43.45 秒失败，根因三处 CS9110：ref struct 主构造捕获 Span 不允许；另五处 MSBuild 连锁失败；0/5 尚未执行。仅把 Span/Budget 改为显式 readonly 字段/普通构造器，不改算法或断言。首失败日志 SHA256 `EE279B3CB702020DF41C786B0F1A9007D612F4816078CF1C3C9924884AEF196D`。
- 第二次实际单 worker Release 70.55 秒，0错误，73已有警告；纯合成真实 5/5，0失败/跳过，416ms，全部退出；G 10.88GiB。源文件 SHA256 `3B5EC361DC1C49F356BA41C662278D19AD1E503C3040B40FAECE5FC56CB80DC3`，夹具 `D04E85543F05A163F9513EECC9FEFCBFEFAB066B111D1CD79A30B10EB591AE36`。source 清单 `40BCB0AAFA9F6C873F346C35D6DB6B383B20DFD5D49918BC8E32312DD9C5D686`；release 日志 `8E4A0DE1BF6074410E7AD025E6025EB2250B216E08967242519EE5F567D4F9AB`；测试日志 `274E8F5D971E3BA042BD3EF0A04672EDEBFB9D6E8916D4F868B372795C581E5A`。

B1.1 独立管理员 authority/显式海报确认及 fake descriptor、B1.2 持久对象/双库迁移与备份/恢复保护、B1.3 管理读取、B2 用户对象 ACL 仍未实施；禁止从文本 grant 推导图片、原始源或播放权限。没有真实 provider 或 HTTP 图像处理入口；S3 另设计。
