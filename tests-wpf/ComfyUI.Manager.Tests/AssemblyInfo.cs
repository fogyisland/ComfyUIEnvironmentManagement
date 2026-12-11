using Xunit;

// ⚠️ 本文件的取舍说明（2026-12-03 实测后修订）
//
// 现象：dotnet test --filter ViewModels 曾「7.9 秒后零输出、240 秒进程仍存活」，
// --blame-hang 报 152 通过 / 0 失败但 testhost 不退出，看着像死锁。
//
// 实测根因（不是死锁，是慢 I/O）：
//   逐段计时定位到 TestDb 构造函数单次耗时 48 秒。
//   继续下探：同一段 SQLite 写操作，
//     C 盘 TEMP  → 122 ms
//     D:\temp    → 30795 ms（约 30 秒，且与 WAL 无关，建表就慢）
//   即 D 盘在本机多项目并发 I/O 下，SQLite 的元数据/journal 操作被放大 ~250 倍。
//   TestDb 用 Path.GetTempPath() 建库，本机 TEMP 指向 D:\temp ⇒ 每个用例 +30~48 秒，
//   798 个用例自然永远跑不完。
//
// 验证：把 TEMP 指向 C 盘 SSD 后，同一套件 458 秒跑完，794 通过 / 0 失败 / 4 跳过。
//
// 因此「禁用并行」不是修复根因的手段，只是把并发 I/O 竞争降到最低的保守选择：
//   多个测试同时往慢盘写 SQLite 会互相加剧排队，串行反而更容易在可接受时间内跑完。
//   在 CI（GitHub runner，C 盘 SSD）上可以安全恢复并行，见下方 TODO。
//
// 真正的改进方向（按收益排序）：
//   1. TestDb 支持环境变量指定目录（如 COMFY_TEST_DB_DIR），慢盘用户可指到 SSD；
//   2. 或改用 SQLite in-memory（":memory:" + shared cache）彻底摆脱磁盘；
//   3. 以上任一落地后，本文件可改为不限制并行。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
