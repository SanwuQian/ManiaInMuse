# TODO

## 待办：用 Probe 采集真实判定参数（等游玩次数多了再做）

状态：探针已实现并部署，**首次采样还没做**；现阶段先用现有参数继续开发。

### 工具

- 源码：`Probe/ManiaInMuseProbe.csproj`（独立 Mod，只读、只记日志）
- 部署：`Mods/ManiaInMuseProbe.dll`
- 日志：`UserData/ManiaInMuse/probe.log`

### 要测的量

1. **跳跃能躲避齿轮的时间**（有效滞空）——`JUMP_ATTACK t` 到齿轮不再被躲开的边界。
2. **齿轮本身的判定时间 / 窗口**——故意吃齿轮，比较 `HURT t` 与齿轮 `tick`。
3. **起跳动画总时长**——`JUMP_ACTION ON → OFF` 的差值。

### 采样方法

1. 进一首有齿轮（`type=2`）的歌，`GEARS` 行会列出全部齿轮时刻（`G`=地面齿轮，`A`=空中齿轮）。
2. **测齿轮判定时间**：故意不跳、吃一次齿轮，看 `HURT t` 与 `ENEMY_MISS_HURT ... tick=` 的差值。
3. **测跳跃躲避时长**：对不同提前量起跳（约 100 / 200 / 300 / 400ms），记录 `JUMP_ATTACK t`、是否出现 `HURT`。
4. 打完把 `probe.log` 贴出来，按时间差算边界。

### 目前临时使用的参数（等实测后再替换）

- `AirHoldSec = 0.400`（有效滞空 400ms）
- `AirborneAnimSec = 0.500`（起跳动画 500ms，不能二段跳）
- `GearRiskLowSec / GearRiskHighSec = 0.400 / 0.600`
- `MusicWindowSec = 0.05`
- `BlockWindowSec = 0.12`

### 采样完成后

拿到实测值后，替换上面这些常量，并回头核对第二阶段/第三阶段统一后的时序逻辑。
