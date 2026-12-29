# 经典引擎格式核对表（Wave 7–10）

本表按参考文件和类名区分 459 个候选项。原有 131 项已接入。本轮核对其余 328 项，确认 5 项已有兼容读取器，新增 36 项，合计 172 项已接入，涉及 80 个引擎目录。其余 287 项尚未确认有可用的注册读取器。

核对范围为 GARbro-Mod 的对应类与 GalForge 经典引擎注册表。先比对标签、魔数、格式名及引擎，再核查可能重叠项的目录字段、数据起点或媒体布局。未接入栏的标签及十六进制值来自参考类，不能单凭相同扩展名或魔数认定兼容。未注册的候选类不计入已接入数。

| 批次 | 清单项 | 原已接入 | 确认已有 | 新接入 | 已接入合计 | 未接入 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Wave 7 | 115 | 52 | 2 | 7 | 61 | 54 |
| Wave 8 | 115 | 28 | 1 | 16 | 45 | 70 |
| Wave 9 | 115 | 23 | 1 | 6 | 30 | 85 |
| Wave 10 | 114 | 28 | 1 | 7 | 36 | 78 |
| 合计 | 459 | 131 | 5 | 36 | 172 | 287 |

新接入的 36 项对应 35 个新注册 ID。Youkai 的两种组文件目录共用一个读取器。下表只列出已支持的布局和限制，回归测试以合成数据为主。详见[格式说明](FORMATS.md)。

## Wave 7

| 组内编号 | 参考文件与类名 | GalForge 注册 ID | 兼容说明 |
| --- | --- | --- | --- |
| 1.01 | `AdvDx/ArcPKD.cs · PkdOpener` | 未接入 | 已有候选类，未注册 |
| 1.02 | `BeF/AudioVZY.cs · VzyAudio` | 未接入 | 已有候选类，未注册 |
| 1.03 | `BeF/ImageALO.cs · AloFormat` | 未接入 | 已有候选类，未注册 |
| 1.04 | `Edoire/ArcARC.cs · ArcOpener` | `archive.edoire.arc` |  |
| 1.05 | `KScript/ArcKPC.cs · KpcOpener` | 未接入 | 已有候选类，未注册 |
| 1.06 | `KScript/ImageKGP.cs · KgpFormat` | 未接入 | 已有候选类，未注册 |
| 1.07 | `KScript/ImageKSL.cs · KslFormat` | 未接入 | 已有候选类，未注册 |
| 1.08 | `Kitsunemimi/ArcPAK.cs · PakOpener` | `archive.kitsunemimi.pak` |  |
| 1.09 | `Nejii/ArcCDT.cs · CdtOpener` | `archive.nejii.cdt` |  |
| 1.10 | `Nejii/ArcPCD.cs · PcdOpener` | `archive.nejii.pcd` |  |
| 1.11 | `Risa/ImageSYG.cs · SygFormat` | `image.risa.syg` |  |
| 1.12 | `TechnoBrain/ArcIPQ.cs · IpqOpener` | `archive.technobrain.ipq` |  |
| 1.13 | `TechnoBrain/AudioWAPE.cs · WapeAudio` | `audio.technobrain.wape` |  |
| 1.14 | `TechnoBrain/ImageIPF.cs · IpfFormat` | `image.technobrain.ipf` |  |
| 1.15 | `TechnoBrain/ImageIPH.cs · IphFormat` | `image.technobrain.iph` | 仅 16 位 |
| 1.16 | `elf/ArcAi5DAT.cs · DatAI5Opener` | 未接入 | DAT/AI5WIN |
| 1.17 | `elf/ArcAi5Win.cs · ArcAI5Opener` | 未接入 | ARC/AI5WIN |
| 1.18 | `elf/ArcHED.cs · PakOpener` | 未接入 | BIN/HED |
| 1.19 | `elf/ArcVOL.cs · VolOpener` | `archive.elf.vol` |  |
| 1.20 | `elf/ArcVSD.cs · VsdOpener` | `archive.elf.vsd` |  |
| 1.21 | `elf/ImageG24.cs · G24Format` | `image.elf.g24` |  |
| 1.22 | `elf/ImageG24.cs · Msk16Format` | `image.elf.msk16` |  |
| 1.23 | `elf/ImageGCC.cs · GccFormat` | 未接入 | GCC 0x6d343252 |
| 1.24 | `elf/ImageGP8.cs · Gp8Format` | `image.elf.gp8` |  |
| 1.25 | `elf/ImageGP8.cs · MskFormat` | `image.elf.msk` |  |
| 1.26 | `elf/ImageGPH.cs · GphFormat` | 未接入 | GPH 0x1D485047 |
| 1.27 | `elf/ImageHIZ.cs · HizFormat` | `image.elf.hiz` | 四平面 BGRA，LZSS |
| 1.28 | `elf/ImageHIZ.cs · HipFormat` | `image.elf.hip` | 首个非空 HIZ 子图 |
| 1.29 | `elf/ImageRMT.cs · RmtFormat` | `image.elf.rmt` |  |
| 2.01 | `Abogado/ArcDSK.cs · DskOpener` | 未接入 | 依赖同名 PFT 簇索引 |
| 2.02 | `Abogado/ArcPAK.cs · PakOpener` | `archive.abogado.pak` | 仅明文，0x48 字节目录记录 |
| 2.03 | `Abogado/AudioADP.cs · AdpAudio` | 未接入 | ADP |
| 2.04 | `Abogado/ImageKG.cs · KgFormat` | 未接入 | KG/ABOGADO |
| 2.05 | `DigitalWorks/ArcBIN.cs · BinOpener` | 未接入 | 索引来自程序或外部方案，区别于 PS2 PAC |
| 2.06 | `DigitalWorks/ArcPAC.cs · PacOpener` | `archive.digitalworks.pac` | 需要同名 HED |
| 2.07 | `DigitalWorks/ArcPACPS2.cs · PacPS2Opener` | `archive.digitalworks.ps2` |  |
| 2.08 | `DigitalWorks/ArcPACsingle.cs · PacSingleOpener` | `archive.digitalworks.lzs` |  |
| 2.09 | `DigitalWorks/ImageTM2.cs · Tim2Format` | `image.kid.klz` | 已有 TIM2 读取器，按图片头和调色板解码 |
| 2.10 | `DigitalWorks/ImageTM2arc.cs · TM2ArkFormat` | `archive.digitalworks.lzs` | 已有 LZS 容器读取器，解压后由 image.kid.klz 读取 TIM2，非直接图片预览 |
| 2.11 | `DigitalWorks/ImageTX.cs · TxFormat` | `image.digitalworks.tx` | 8 / 24 / 32 位 |
| 2.12 | `Entergram/ArcPacV1.cs · PacOpenerV1` | `archive.pac.ver1` | 扩展原有读取器，支持 UTF-8 名称与 48 / 52 字节记录，压缩限 QuickLZ 3 级 |
| 2.13 | `Kaas/ArcKAAS.cs · PdOpener` | 未接入 | PD/KAAS |
| 2.14 | `Kaas/ArcPB.cs · PbOpener` | `archive.kaas.pb` |  |
| 2.15 | `Kaas/AudioKAAS.cs · KaasAudio` | `audio.kaas.kaas` |  |
| 2.16 | `Kaas/ImageKAAS.cs · PicFormat` | 未接入 | PIC/KAAS |
| 2.17 | `Macintosh/ImagePICT.cs · PictFormat` | 未接入 | PICT/MAC，含 0x54434950 签名 |
| 2.18 | `Mebius/AudioKOE.cs · KoeAudio` | 未接入 | KOE/MEBIUS 0x46464952 |
| 2.19 | `Mebius/ImageMCG.cs · McgFormat` | 未接入 | MCG/MEBIUS 0x0247434D |
| 2.20 | `Stack/ArcGPK.cs · GpkOpener` | 未接入 | GPK/STACK |
| 2.21 | `VnEngine/ArcAXR.cs · AxrOpener` | 未接入 | AXR 0x65525841 |
| 2.22 | `VnEngine/ImageZAW.cs · ZawFormat` | `image.vnengine.zaw` |  |
| 2.23 | `Winters/ArcCFP.cs · CfpOpener` | `archive.winters.cfp` |  |
| 2.24 | `Winters/ArcDAT.cs · DatOpener` | `archive.winters.dat` |  |
| 2.25 | `Winters/ArcIFP.cs · IfpOpener` | `archive.winters.ifp` |  |
| 2.26 | `Winters/ArcIFX.cs · IfxOpener` | `archive.winters.ifx` |  |
| 2.27 | `uGOS/ArcDET.cs · DetOpener` | 未接入 | 依赖 NME 及 ATM / AT2 索引 |
| 2.28 | `uGOS/ImageBMP.cs · DetBmpFormat` | 未接入 | BMP/uGOS |
| 2.29 | `uGOS/ImageTXT.cs · TxtFormat` | 未接入 | TXT/uGOS |
| 3.01 | `Aims/ArcPACK.cs · PackOpener` | 未接入 | PACK/AIMS 0x4B434150 |
| 3.02 | `Banana/ArcPK.cs · PkOpener` | 未接入 | PK/BANANA |
| 3.03 | `Banana/ImageGEC.cs · GecFormat` | 未接入 | GEC |
| 3.04 | `Banana/ImageMAG.cs · MagFormat` | 未接入 | MAG |
| 3.05 | `BlackCyc/ArcGPK.cs · GpkOpener` | 未接入 | 依赖同名 GTB |
| 3.06 | `BlackCyc/ArcVPK.cs · VpkOpener` | 未接入 | 依赖同名 VTB，区别于 Tanaka VPK |
| 3.07 | `BlackCyc/AudioVAW.cs · VawAudio` | 未接入 | VAW |
| 3.08 | `BlackCyc/ImageDWQ.cs · DwqFormat` | 未接入 | DWQ |
| 3.09 | `Dac/ArcDPK.cs · DpkOpener` | 未接入 | DPK 0x004b5044 |
| 3.10 | `Dac/ImageDGC.cs · DgcFormat` | 未接入 | DGC 0x00434744 |
| 3.11 | `GScripter/ArcDATA.cs · DataOpener` | 未接入 | DAT/GScripter，偏移和长度在记录的 0x20 / 0x24 |
| 3.12 | `Maika/ArcBK.cs · BkOpener` | 未接入 | 末尾为位流压缩目录 |
| 3.13 | `Maika/ArcMIK01.cs · MikOpener` | `archive.maika.mik01` | MIK01 / USG01，支持原始条目、C1 / D1 / F1 和 BPR，E1 仅列出 |
| 3.14 | `Maika/ArcMK2.cs · Mk2Opener` | 未接入 | DAT/MK2 0x2E324B4D |
| 3.15 | `Maika/AudioWV5.cs · Wv5Audio` | `audio.maika.wv5` | 单声道和双声道差分 PCM |
| 3.16 | `Mugi/ArcBIN.cs · BinOpener` | `archive.mugi.bin` |  |
| 3.17 | `Otemoto/ArcTLZ.cs · TlzOpener` | `archive.otemoto.tlz` |  |
| 3.18 | `Otemoto/ImageMAG.cs · MagFormat` | 未接入 | MAG/MAKI02 0x494B414D |
| 3.19 | `Primel/ArcPCF.cs · PcfOpener` | 未接入 | PCF 0x6B636150 |
| 3.20 | `Primel/AudioWBC.cs · WbcAudio` | 未接入 | WBC 0x46434257 |
| 3.21 | `Primel/ImageGBC.cs · GbcFormat` | 未接入 | GBC 0x46434247 |
| 3.22 | `TechGian/ArcBIN.cs · BinOpener` | 未接入 | BIN/RFIL 0x4C494652 |
| 3.23 | `Triangle/ArcBMX.cs · BmxOpener` | `archive.triangle.bmx` | 含 fACE 压缩条目，支持 WAX / FX / GX |
| 3.24 | `Triangle/ArcCGF.cs · CgfOpener` | 未接入 | 带标志位的 0x14 / 0x20 记录 |
| 3.25 | `Triangle/ArcDAT.cs · DatOpener` | `archive.triangle.dat` |  |
| 3.26 | `Triangle/ArcIAF.cs · IafOpener` | `archive.triangle.iaf` | 拆分帧，帧内图像编码另计 |
| 3.27 | `Triangle/ArcSUD.cs · SudOpener` | `archive.triangle.sud` |  |
| 3.28 | `Triangle/ImageIAF.cs · IafFormat` | 未接入 | IAF |
| 3.29 | `Triangle/ImageTRI.cs · TriFormat` | `image.triangle.tri` | TRIz 压缩 BMP |
| 4.01 | `Carriere/ArcARC.cs · ArcOpener` | `archive.carriere.arc` |  |
| 4.02 | `Carriere/ArcARC.cs · ScenarioArcOpener` | 未接入 | 已有候选类，未注册 |
| 4.03 | `Carriere/ImageCGD.cs · CgdFormat` | `image.carriere.cgd` |  |
| 4.04 | `Cherry/ArcCherry.cs · PakOpener` | 未接入 | 已有候选类，未注册 |
| 4.05 | `Cherry/ArcCherry.cs · Pak2Opener` | 未接入 | 已有候选类，未注册 |
| 4.06 | `Cherry/ArcMyk.cs · DatOpener` | `archive.cherry.dat` |  |
| 4.07 | `Cherry/ImageGRP.cs · GrpFormat` | 未接入 | 已有候选类，未注册 |
| 4.08 | `Cherry/ImageGRP.cs · Grp3Format` | 未接入 | 已有候选类，未注册 |
| 4.09 | `Cherry/ImageGRP.cs · GrpEncFormat` | 未接入 | 已有候选类，未注册 |
| 4.10 | `ClickTeam/ArcMF.cs · MfOpener` | `archive.clickteam.mfs` |  |
| 4.11 | `Foster/ArcC24.cs · C24Opener` | `archive.foster.c24` | 多帧容器，单帧由图像解码器处理 |
| 4.12 | `Foster/ArcC24.cs · C25Opener` | `archive.foster.c25` | 多帧容器，单帧由图像解码器处理 |
| 4.13 | `Foster/ArcFA2.cs · Fa2Opener` | `archive.foster.fa2` |  |
| 4.14 | `Foster/ImageC24.cs · C24Format` | `image.foster.c24` |  |
| 4.15 | `Foster/ImageC25.cs · C25Format` | `image.foster.c25` |  |
| 4.16 | `HCSystem/ArcPAK.cs · PakOpener` | `archive.hcsystem.pak` | 仅明文目录，支持短名称和 UTF-16 名称 |
| 4.17 | `HCSystem/ImageOPF.cs · OpfFormat` | `image.hcsystem.opf` |  |
| 4.18 | `HSP/ArcDPM.cs · DpmOpener` | 未接入 | 已有候选类，未注册 |
| 4.19 | `OneUp/ArcARC.cs · ArcOpener` | `archive.oneup.arc` |  |
| 4.20 | `Strikes/ArcPCK.cs · PckOpener` | 未接入 | 已有候选类，未注册 |
| 4.21 | `Strikes/ImageLAG.cs · LagFormat` | `image.strikes.lag` | 仅 24 位，可带独立透明通道 |
| 4.22 | `StudioEgo/ArcEGO.cs · DatOpener` | `archive.ego.dat1` |  |
| 4.23 | `StudioEgo/ArcEGO.cs · OldDatOpener` | `archive.ego.dat0` |  |
| 4.24 | `StudioEgo/ArcPAK0.cs · Pak0Opener` | 未接入 | 已有候选类，未注册 |
| 4.25 | `StudioEgo/ImageANT.cs · AntFormat` | `image.ego.ant` |  |
| 4.26 | `SysD/ArcDPK.cs · DpkOpener` | `archive.sysd.dpk` |  |
| 4.27 | `SysD/AudioDWV.cs · DwvAudio` | `audio.sysd.dwv` |  |
| 4.28 | `SysD/ImageDBM.cs · DbmFormat` | `image.sysd.dbm` |  |

## Wave 8

| 组内编号 | 参考文件与类名 | GalForge 注册 ID | 兼容说明 |
| --- | --- | --- | --- |
| 1.01 | `BellDa/ArcDAT.cs · BldOpener` | `archive.bellda.bld` | BLD00 / 01 / 012 / 03，支持 C1 / D1 / F1 和 BPR，E1 仅列出 |
| 1.02 | `BellDa/AudioPW.cs · PwAudio` | `audio.bellda.pw` |  |
| 1.03 | `BellDa/ImageCP.cs · CpFormat` | 未接入 | BMP/CP |
| 1.04 | `Ellefin/ArcEPK.cs · EpkOpener` | 未接入 | EPK/Ellefin |
| 1.05 | `Irrlicht/ArcARK.cs · ArkOpener` | 未接入 | ARK |
| 1.06 | `Irrlicht/ArcPACK.cs · PackOpener` | `archive.irrlicht.pack` |  |
| 1.07 | `Kurumi/ImageGRA.cs · GraFormat` | 未接入 | GRA/VS 0x67726956 |
| 1.08 | `Masys/ArcMGD.cs · MgdOpener` | 未接入 | MGD |
| 1.09 | `Masys/ArcMGS.cs · MgsOpener` | 未接入 | MGS |
| 1.10 | `Masys/ImageAG.cs · AgFormat` | 未接入 | ACG 0x00644741 |
| 1.11 | `Masys/ImageALP.cs · AlpFormat` | `image.masys.alp` |  |
| 1.12 | `Scoop/ArcAPG.cs · ApgOpener` | `archive.scoop.apg` |  |
| 1.13 | `Scoop/ArcGX.cs · GxOpener` | `archive.scoop.gx` |  |
| 1.14 | `Scoop/ImageSCP.cs · ScpFormat` | 未接入 | SCP 0x7A504353 |
| 1.15 | `Selene/ArcKCAP.cs · PackOpener` | 未接入 | KCAP 的 Selene 布局，不能按 Leaf KCAP 计入 |
| 1.16 | `Seraphim/ArcArchAngel.cs · DatOpener` | 未接入 | DAT/ARCH |
| 1.17 | `Seraphim/ArcCP3.cs · Cp3Opener` | `archive.seraphim.cp3` | 多帧容器，空槽跳过并保留序号 |
| 1.18 | `Seraphim/ArcMC.cs · McOpener` | `archive.seraphim.mc` |  |
| 1.19 | `Seraphim/ArcSCN.cs · ScnOpener` | 未接入 | SERAPH/SCN |
| 1.20 | `Seraphim/ArcSCN.cs · Scn95Opener` | 未接入 | SCN/ARCH |
| 1.21 | `Seraphim/ArcSeraph.cs · ArchPacOpener` | 未接入 | SERAPH/ARCH |
| 1.22 | `Seraphim/ArcVoice.cs · VoiceDatOpener` | `archive.seraphim.voice` | Voice 数字或 Voicepac 文件名，RIFF / OggS 两种索引 |
| 1.23 | `Seraphim/ImageCP3.cs · Cp3Format` | `image.seraphim.cp3` |  |
| 1.24 | `Seraphim/ImageSeraph.cs · SeraphCfImage` | 未接入 | CF 0x4643 |
| 1.25 | `Seraphim/ImageSeraph.cs · SeraphCtImage` | 未接入 | CT 0x5443 |
| 1.26 | `Seraphim/ImageSeraph.cs · SeraphCbImage` | 未接入 | CB |
| 1.27 | `Seraphim/ImageSeraph.cs · SeraphCxImage` | 未接入 | CX 0x5843 |
| 1.28 | `Succubus/ArcARC.cs · ArcOpener` | `archive.succubus.arc1` |  |
| 1.29 | `Succubus/ImageGH.cs · GhFormat` | 未接入 | GH 0x33504847 |
| 2.01 | `BlueGale/ArcSNN.cs · SnnOpener` | 未接入 | 依赖同名 INX |
| 2.02 | `BlueGale/ImageBBM.cs · BbmFormat` | `image.bluegale.bbm` | 还原前 100 字节后读取 BMP |
| 2.03 | `BlueGale/ImageZBM.cs · ZbmFormat` | `image.bluegale.zbm` | amp_ v1，位流压缩 BMP |
| 2.04 | `BlueGale/VideoAMV.cs · AmvOpener` | 未接入 | AMPV 0x56706D61 |
| 2.05 | `Dogenzaka/ArcBIN.cs · BinOpener` | 未接入 | BIN/Dogenzaka |
| 2.06 | `Dogenzaka/ArcBIN.cs · GamedatOpener` | 未接入 | BIN/Dogenzaka/2 |
| 2.07 | `Dogenzaka/ImageRSA.cs · Rc4PngFormat` | 未接入 | PNG/RC4 0xC4F7F61A |
| 2.08 | `FamilyAdvSystem/ArcCSAF.cs · CsafOpener` | 未接入 | CSAF 0x46415343 |
| 2.09 | `Misc/ArcBIN.cs · BinOpener` | 未接入 | BIN/? |
| 2.10 | `Mixwill/ArcARC0.cs · Arc0Opener` | 未接入 | 名称字段与 Tanaka ARC0 不同 |
| 2.11 | `Mixwill/ImagePB00.cs · Pb00Format` | 未接入 | PB00 0x30304250 |
| 2.12 | `StudioJikkenshitsu/ArcUMPK.cs · PakOpener` | 未接入 | PAC/UMPK 0x4B504D55 |
| 2.13 | `StudioJikkenshitsu/ImageDAT.cs · SpDatFormat` | 未接入 | DAT/SPEED |
| 2.14 | `StudioJikkenshitsu/ImageGRC.cs · GrcFormat` | 未接入 | GRC 0x08 |
| 2.15 | `StudioJikkenshitsu/ImageGRD.cs · GrdFormat` | 未接入 | GRD 魔数，与 Silky CMP_ 不同 |
| 2.16 | `SuperNekoX/ArcGPC.cs · GpcOpener` | 未接入 | GPC7 0x37637047 |
| 2.17 | `Sviu/ArcKLZ.cs · KlzOpener` | 未接入 | KLZ 0x355A4C4B |
| 2.18 | `Sviu/ArcPKZ.cs · PkzOpener` | 未接入 | PKZ 0x305A4B50 |
| 2.19 | `Sviu/AudioKOG.cs · KogAudio` | `audio.sviu.kog` | 提取 Ogg 数据流 |
| 2.20 | `Sviu/AudioKPV.cs · KpvAudio` | `audio.sviu.kpv` | 仅方法 4，16 位 PCM |
| 2.21 | `Sviu/ImageGBP.cs · GbpFormat` | 未接入 | GBP 0x50425947 |
| 2.22 | `Sviu/ImageJBP.cs · JbpFormat` | `image.sviu.jbp` | 复用 JBP 解码，尚缺独立完整样本验证 |
| 2.23 | `Sviu/ImageKBP.cs · KbpFormat` | `image.sviu.kbp` |  |
| 2.24 | `Sviu/VideoMOV.cs · MovOpener` | 未接入 | MOV 0x31564F4D |
| 2.25 | `Tmr-Hiro/ArcPAC.cs · PacOpener` | 未接入 | PAC/TMR-HIRO |
| 2.26 | `Tmr-Hiro/AudioTmr.cs · TmrHiroAudio` | `audio.tmrhiro.tmr` |  |
| 2.27 | `Tmr-Hiro/ImageGRD.cs · GrdFormat` | 未接入 | GRD/TMR-HIRO |
| 2.28 | `YaneSDK/ArcDAT.cs · PakOpener` | 未接入 | DAT/YaneSDK |
| 2.29 | `YaneSDK/ArcHibiki.cs · HDatOpener` | 未接入 | DAT/hibiki |
| 3.01 | `Ads/ArcPAC.cs · PacOpener` | 未接入 | PAC/ADS |
| 3.02 | `Ads/ArcPOG.cs · PogOpener` | `archive.ads.pog` | 偏移表和独立名称表 |
| 3.03 | `Apricot/ArcDAT.cs · Mpf2Opener` | 未接入 | DAT/MPF2 0x3246504D |
| 3.04 | `Bruns/AudioUM3.cs · Um3Audio` | 未接入 | UM3 0xAC9898B0 |
| 3.05 | `Bruns/ImageEENC.cs · EencFormat` | 未接入 | EENC 0x434E4545 |
| 3.06 | `Groover/ArcPCG.cs · DatOpener` | 未接入 | DAT/PCG |
| 3.07 | `Lambda/ArcCLS.cs · ClsOpener` | `archive.lambda.cls` |  |
| 3.08 | `Lambda/ArcLAX.cs · LaxOpener` | 未接入 | LAX 0x70614C24 |
| 3.09 | `Lambda/ImageCLS.cs · ClsFormat` | 未接入 | CLS 0x5F534C43 |
| 3.10 | `MyAdv/ArcPAC.cs · PacOpener` | `archive.myadv.pac` |  |
| 3.11 | `NekoSDK/ArcDAT.cs · DatOpener` | 未接入 | DAT/NekoSDK |
| 3.12 | `NekoSDK/ArcPAK.cs · PakOpener` | 未接入 | NEKOPACK/4 0x4F4B454E |
| 3.13 | `Slg/ArcSPD.cs · SpdOpener` | `archive.slg.spd` | 需要同名 SPL |
| 3.14 | `Slg/ArcSZS.cs · SzsOpener` | 未接入 | SZS 0x31535A53 |
| 3.15 | `Slg/AudioVOI.cs · VoiAudio` | `audio.slg.voi` | 变长头，提取内嵌 Ogg |
| 3.16 | `Slg/ImageALB.cs · AlbFormat` | 未接入 | ALB 0x31424C41 |
| 3.17 | `Slg/ImageTIG.cs · TigFormat` | 未接入 | TIG 0x7CF3C28B |
| 3.18 | `Slg/ImageTIG.cs · TicFormat` | 未接入 | TIC 0x15A44A01 |
| 3.19 | `Slg/ImageTIM.cs · TimFormat` | 未接入 | TIM/SLG |
| 3.20 | `UMeSoft/ArcMGX.cs · MgxOpener` | `archive.umesoft.mgx` | 按偏移表逐帧提取 GRX |
| 3.21 | `UMeSoft/ArcMGX.cs · MgxFormat` | `image.umesoft.mgx` | 预览首个 GRX |
| 3.22 | `UMeSoft/ArcPK.cs · PkOpener` | 未接入 | PK |
| 3.23 | `UMeSoft/ImageGRX.cs · GrxFormat` | `image.umesoft.grx` | 原始及压缩像素，8 / 15 / 16 / 24 / 32 位，16 / 24 / 32 位可带独立透明度 |
| 3.24 | `UMeSoft/ImageGRX.cs · SgxFormat` | `image.umesoft.sgx` | 读取内嵌 GRX 图集 |
| 3.25 | `Valkyria/ArcAM2.cs · Am2Opener` | `archive.valkyria.am2` |  |
| 3.26 | `Valkyria/ArcDAT.cs · DatOpener` | 未接入 | DAT/VALKYRIA |
| 3.27 | `Valkyria/ImageMAL.cs · MalFormat` | `image.valkyria.mal` |  |
| 3.28 | `Valkyria/ImageMG2.cs · Mg2Format` | 未接入 | MG2 |
| 3.29 | `VnSystem/ArcVFS.cs · VfsOpener` | `archive.vnsystem.vfs` |  |
| 4.01 | `Ail/ArcAil.cs · DatOpener` | 未接入 | DAT/Ail |
| 4.02 | `Ail/ArcLNK2.cs · Lnk2Opener` | 未接入 | DAT/LNK2 0x324B4E4C |
| 4.03 | `Ankh/ArcDAT.cs · DatOpener` | `archive.ankh.dat` |  |
| 4.04 | `Ankh/ArcGRP.cs · GrpOpener` | 未接入 | GRP/ICE |
| 4.05 | `Ankh/AudioPCM.cs · IceAudio` | `audio.ankh.pcm` |  |
| 4.06 | `Ankh/ImageGPD.cs · GpdFormat` | `image.ankh.gpd` |  |
| 4.07 | `Ankh/ImageMSK.cs · MskFormat` | `image.ankh.msk` |  |
| 4.08 | `Artdink/ArcDAT.cs · DatOpener` | 未接入 | DAT/ARTDINK 0x58444950 |
| 4.09 | `Artdink/ImageAGI.cs · AgiFormat` | `image.artdink.agi` | 首张纹理 |
| 4.10 | `Artdink/ImageFAC.cs · FacFormat` | `image.artdink.fac` | 特征查找受探测预算限制 |
| 4.11 | `Artdink/ImageTAG.cs · TagFormat` | `image.artdink.tag` |  |
| 4.12 | `Artdink/ImageTEX.cs · TexFormat` | `image.artdink.tex` |  |
| 4.13 | `Artdink/ImageTXF.cs · TxfFormat` | `image.artdink.txf` |  |
| 4.14 | `DaiSystem/ArcPAC.cs · PacOpener` | 未接入 | PAC/DAI 0x5F494144 |
| 4.15 | `DenSDK/ArcDAF.cs · Daf1Opener` | `archive.densdk.daf1` | 可变长目录，原始和 zlib 条目 |
| 4.16 | `DenSDK/ArcDAF.cs · Daf2Opener` | `archive.densdk.daf2` | 已有 DAF2 读取器，含 0x34 旧版记录与 zlib 目录 |
| 4.17 | `Headlock/ArcDAT.cs · DatOpener` | 未接入 | DAT/HEADLOCK |
| 4.18 | `LiveMaker/ArcGALX.cs · GalXOpener` | 未接入 | GAL/X 0x656C6147 |
| 4.19 | `LiveMaker/ArcVF.cs · VffOpener` | 未接入 | DAT/vf 0x666676 |
| 4.20 | `LiveMaker/ImageGAL.cs · GalFormat` | 未接入 | GAL 0x656C6147 |
| 4.21 | `LiveMaker/ImageGALX.cs · GalXFormat` | 未接入 | GAL/X200 0x656C6147 |
| 4.22 | `PalmTree/ArcAR.cs · ArcOpener` | 未接入 | ARC/AR |
| 4.23 | `Pandora/ArcPBX.cs · PbxOpener` | 未接入 | PBX 0x646E6150 |
| 4.24 | `Pandora/ImageXL24.cs · Xl24Format` | 未接入 | XL24 0x34324C58 |
| 4.25 | `Youkai/ArcDAT.cs · GrpDatOpener` | `archive.youkai.group` | 共用 0x110 字节目录，原始及 ACMPRS03 / PRS06X，含 LZSS |
| 4.26 | `Youkai/ArcDAT.cs · DatOpener` | `archive.youkai.group` | 同上，去除 PR3 后缀 |
| 4.27 | `Youkai/ArcDAT.cs · SoundDatOpener` | `archive.youkai.sound` | 内联名称和数据 |
| 4.28 | `Youkai/ArcDAT.cs · VoiceDatOpener` | `archive.youkai.voice` | 0x108 字节目录记录 |

## Wave 9

| 组内编号 | 参考文件与类名 | GalForge 注册 ID | 兼容说明 |
| --- | --- | --- | --- |
| 1.01 | `EmonEngine/ArcEME.cs · EmeOpener` | 未接入 | EME 0x44455252 |
| 1.02 | `Eternity/ArcGLNK.cs · GlnkOpener` | `archive.eternity.glnk` |  |
| 1.03 | `Eternity/ArcMiris.cs · DatOpener` | 未接入 | DAT/MIRIS |
| 1.04 | `Eternity/ImageSGF.cs · SgfFormat` | 未接入 | SGF 0x644753 |
| 1.05 | `Ism/ArcISA.cs · IsaOpener` | `archive.ism.isa` | 明文 ARCHIVED / ENGLISH，短名与长名记录 |
| 1.06 | `Ism/ImageISG.cs · IsgFormat` | 未接入 | ISG 0x204d5349 |
| 1.07 | `Littlewitch/ArcDAT.cs · DatOpener` | 未接入 | DAT/RepiPack 0x69706552 |
| 1.08 | `MicroVision/ArcARC.cs · ArcOpener` | 未接入 | ARC1 的独立名称索引，区别于 Succubus |
| 1.09 | `MicroVision/ArcGSD.cs · GsdOpener` | `archive.microvision.gsd` |  |
| 1.10 | `MicroVision/AudioIKM.cs · IkmAudio` | `audio.microvision.ikm` | 提取 Ogg 数据流 |
| 1.11 | `MicroVision/ImageGPC.cs · GpcFormat` | `image.microvision.gpc` | 仅 0x2000 分支 |
| 1.12 | `ScrPlayer/ArcPAK.cs · PakOpener` | 未接入 | PAK/ScrPlayer 0x6B636170 |
| 1.13 | `ScrPlayer/ImageI.cs · Img2Format` | 未接入 | IMG2 0x32474D49 |
| 1.14 | `ScrPlayer/ImageIMG.cs · ImgFormat` | 未接入 | IMG 0x20474D49 |
| 1.15 | `SideB/ArcDAT.cs · DatOpener` | 未接入 | DAT/SIDEB 0x00030006 |
| 1.16 | `Tanaka/ArcARC0.cs · Arc0Opener` | `archive.tanaka.arc0` |  |
| 1.17 | `Tanaka/ArcARCG.cs · ArcGOpener` | 未接入 | ARCG 0x47435241 |
| 1.18 | `Tanaka/ArcBMX.cs · BmxOpener` | `archive.tanaka.bmx` |  |
| 1.19 | `Tanaka/ArcMBF.cs · MbfOpener` | `archive.tanaka.mbf` |  |
| 1.20 | `Tanaka/ArcSMV.cs · SmvOpener` | 未接入 | SMV 0x31564D53 |
| 1.21 | `Tanaka/ArcVPK.cs · VpkOpener` | `archive.tanaka.vpk` |  |
| 1.22 | `Tanaka/ArcWRC.cs · WrcOpener` | `archive.tanaka.wvx` |  |
| 1.23 | `Tanaka/ArcWSM.cs · Wsm2Opener` | `archive.tanaka.wsm2` | WSM2 / WSM3，名称映射与 0x20 字节目录记录 |
| 1.24 | `Tanaka/ArcWSM.cs · Wsm0Opener` | `archive.tanaka.wsm0` | 补 44.1 kHz 双声道 16 位 WAV 头 |
| 1.25 | `Tanaka/ArcWSM.cs · Wsm1Opener` | `archive.tanaka.wsm1` | 按条目音频参数补 WAV 头 |
| 1.26 | `Tanaka/ArcWSM.cs · Wsm4Opener` | `archive.tanaka.wsm4` | 0x24 字节条目和独立名称记录 |
| 1.27 | `Tanaka/ImageBC.cs · BcFormat` | 未接入 | BC |
| 1.28 | `TanukiSoft/ArcTAC.cs · TacOpener` | 未接入 | TAC 0x63724154 |
| 1.29 | `TanukiSoft/ImageAF.cs · AmapFormat` | `image.tanukisoft.af` |  |
| 2.01 | `CsWare/ArcARC2.cs · Arc2Opener` | 未接入 | DAT/ARC2 0x32637261 |
| 2.02 | `CsWare/ArcDAT.cs · PakOpener` | `archive.csware.dat` | zlib 目录，原样提取条目 |
| 2.03 | `CsWare/ArcPCS.cs · PcsOpener` | 未接入 | PCS 0x53434350 |
| 2.04 | `CsWare/AudioAF2.cs · Af2Audio` | 未接入 | 参考实现仅解析音频参数，未返回音频流 |
| 2.05 | `CsWare/ImageB5.cs · B5Format` | 未接入 | B5 0x773562 |
| 2.06 | `CsWare/ImageBPC.cs · BpcFormat` | 未接入 | BPC 0x28 |
| 2.07 | `CsWare/ImageGDT.cs · GdtFormat` | 未接入 | GDT/AGS 0x314144 |
| 2.08 | `Fog/ArcDAT.cs · DatOpener` | 未接入 | DAT/FOG |
| 2.09 | `Mnp/ArcMMA.cs · MmaOpener` | 未接入 | MMA 0x21435241 |
| 2.10 | `MokoPro/CompressedFile.cs · NNNNBmpFormat` | 未接入 | BMP/NNNN 0x4E4E4E4E |
| 2.11 | `MokoPro/CompressedFile.cs · NNNNOggAudio` | 未接入 | OGG/NNNN 0x4E4E4E4E |
| 2.12 | `MokoPro/CompressedFile.cs · NNNNOpener` | 未接入 | DAT/NNNN 0x4E4E4E4E |
| 2.13 | `Morning/ArcPAK.cs · PakOpener` | 未接入 | PAK/MORNING 0x58668F8B |
| 2.14 | `Morning/ArcTTD.cs · TtdOpener` | 未接入 | TTD 0x4352462E |
| 2.15 | `Musica/ArcANI.cs · AniOpener` | `archive.musica.ani` | 各帧导出为 PNG，不保留动画时间轴 |
| 2.16 | `Musica/ArcMIP.cs · MipOpener` | 未接入 | MIP |
| 2.17 | `Musica/ArcPAK.cs · PakOpener` | 未接入 | PAK，可变长索引 |
| 2.18 | `Musica/ArcPAZ.cs · PazOpener` | `archive.minori.paz` | 已有 Minori PAZ，依赖适配方案，64 位条目偏移及对齐长度 |
| 2.19 | `Musica/ArcSQZ.cs · SqzOpener` | `archive.musica.sqz` | 各帧导出为 PNG，不保留动画时间轴 |
| 2.20 | `Tail/ArcCAF.cs · CafOpener` | 未接入 | CAF 0x30464143 |
| 2.21 | `Tail/ArcPKG.cs · PkgOpener` | `archive.tail.pkg` |  |
| 2.22 | `Tail/ImageCFP.cs · CfpFormat` | 未接入 | CFP 0x20424552 |
| 2.23 | `Tail/ImageCFP.cs · Cfp2Format` | 未接入 | CFP/REB2 0x32424552 |
| 2.24 | `Tamamo/ArcPCK.cs · PckOpener` | 未接入 | PCK/TAMAMO 0x4B434150 |
| 2.25 | `TopCat/ArcTCD1.cs · Tcd1Opener` | 未接入 | TCD1 0x31444354 |
| 2.26 | `TopCat/ArcTCD3.cs · TcdOpener` | 未接入 | TCD 0x33444354 |
| 2.27 | `TopCat/ImageSPD.cs · SpdFormat` | 未接入 | SPD 0x43445053 |
| 2.28 | `aNCHOR/ArcFPD.cs · FpdOpener` | 未接入 | FPD 0x00445046 |
| 2.29 | `aNCHOR/AudioFCD.cs · FcdAudio` | 未接入 | FCD 0x00444346 |
| 3.01 | `Actgs/ArcCG.cs · CgOpener` | 未接入 | CG/ACTGS |
| 3.02 | `Actgs/ArcCG.cs · ArcCgOpener` | 未接入 | CG/ACTGS/2 |
| 3.03 | `Actgs/ArcDAT.cs · DatOpener` | 未接入 | DAT/ACTGS |
| 3.04 | `Actgs/ImagePB6.cs · Pb6Format` | 未接入 | PB6 |
| 3.05 | `AdvRun/ArcARD.cs · ArdOpener` | 未接入 | ARD |
| 3.06 | `AdvRun/ImagePIZ.cs · PizFormat` | `image.advrun.piz` |  |
| 3.07 | `Bonk/ArcPACK.cs · PackOpener` | 未接入 | PACK/BONK |
| 3.08 | `ComicPlayer/ArcCP3.cs · Cp3Opener` | 未接入 | CP3/CM 0x50334D43 |
| 3.09 | `ComicPlayer/ArcCPF.cs · CpfOpener` | 未接入 | CPF 0x394D4349 |
| 3.10 | `Gss/ArcARC.cs · LsdOpener` | 未接入 | ARC/LSD |
| 3.11 | `Hexenhaus/ArcARCC.cs · ArcOpener` | 未接入 | ARCC 0x43435241 |
| 3.12 | `Hexenhaus/ArcODIO.cs · BinOpener` | 未接入 | BIN/ODIO 0x4F49444F |
| 3.13 | `Hexenhaus/ArcWAG.cs · WagOpener` | 未接入 | WAG/IAF 0x5F464149 |
| 3.14 | `Hexenhaus/ArcWAG.cs · ImgdFormat` | 未接入 | IMGD/WAG 0x44474D49 |
| 3.15 | `Marble/ArcDNS.cs · DnsOpener` | 未接入 | DNS |
| 3.16 | `Marble/ArcMBL.cs · MblOpener` | 未接入 | MBL |
| 3.17 | `Marble/ArcMBL.cs · GraMblOpener` | 未接入 | MBL/GRA |
| 3.18 | `Marble/AudioWADY.cs · WadyAudio` | 未接入 | WAY 0x59444157 |
| 3.19 | `Marble/ImagePRS.cs · PrsFormat` | 未接入 | PRS |
| 3.20 | `Marble/ImageYP.cs · YpFormat` | 未接入 | PRS/YP |
| 3.21 | `Marble/VideoANIM.cs · AnimOpener` | 未接入 | ANIM/MARBLE |
| 3.22 | `NekoNyan/ArcDAT.cs · NekoNyanDATOpenerV1` | 未接入 | DAT/NekoNyan |
| 3.23 | `Nekopunch/ArcPAK.cs · PakOpener` | `archive.nekopunch.pak` |  |
| 3.24 | `Nekopunch/ImagePBM.cs · PbmFormat` | `image.nekopunch.pbm` |  |
| 3.25 | `VnMaker/ArcZIP.cs · ZipOpener` | 未接入 | VnMaker 专用封装，区别于标准 ZIP |
| 3.26 | `VnMaker/AudioMP3.cs · AudioMP3` | 未接入 | MP3/VnMaker Encrypted MP3 Audio |
| 3.27 | `VnMaker/AudioOGG.cs · AudioOGG` | 未接入 | OGG/VnMaker Encrypted OGG Audio |
| 3.28 | `VnMaker/ImagePNG.cs · PngFormat` | 未接入 | PNG/VnMaker Encrypted PNG Image |
| 3.29 | `YuukiNovel/ArcYuuki.cs · YuukiOpener` | 未接入 | PackageFile2 |
| 4.01 | `Abel/ArcARC.cs · ArcOpener` | 未接入 | ARC/ADVENGINE 0x00637261 |
| 4.02 | `Abel/ArcBIN.cs · FilepakOpener` | `archive.abel.bin` |  |
| 4.03 | `Abel/ArcFPK.cs · FpkOpener` | `archive.abel.fpk` |  |
| 4.04 | `Abel/ImageCBF.cs · CbfFormat` | 未接入 | CBF 0x31464243 |
| 4.05 | `Abel/ImageGPS.cs · GpsFormat` | 未接入 | GPS 0x535047 |
| 4.06 | `Amaterasu/ArcAMI.cs · AmiOpener` | 未接入 | AMI 0x00494D41 |
| 4.07 | `Amaterasu/ImageGRP.cs · GrpFormat` | `image.amaterasu.grp` |  |
| 4.08 | `Aoi/ArcBOX.cs · BoxOpener` | 未接入 | BOX 0x42494F41 |
| 4.09 | `Aoi/ArcBOX.cs · AoiMyOpener` | 未接入 | AOIMY 0x4D494F41 |
| 4.10 | `Aoi/ArcBOX.cs · AoiMyUnicodeOpener` | 未接入 | AOIMY/UNICODE 0x004F0041 |
| 4.11 | `Aoi/ArcVFS.cs · VfsOpener` | `archive.aoi.vfs` | VF / VL，压缩标记条目按原始字节导出 |
| 4.12 | `Aoi/AudioAOG.cs · AogAudio` | `audio.aoi.aog` | 提取 Ogg 数据流 |
| 4.13 | `Aoi/ImageAGF.cs · AgfFormat` | 未接入 | AGF/AOI 0x464741 |
| 4.14 | `DjSystem/ArcDAT.cs · DatOpener` | 未接入 | DAT/DJSYSTEM 0x454C4946 |
| 4.15 | `Emic/ArcPACK.cs · PacOpener` | 未接入 | PAC/EMIC 0x4B434150 |
| 4.16 | `Emic/ImageMWP.cs · MwpFormat` | `image.emic.mwp` |  |
| 4.17 | `Hecate/ArcDAT.cs · DatOpener` | 未接入 | DAT/HECATE |
| 4.18 | `MAI/ArcMAI.cs · ArcOpener` | 未接入 | MAI 0x0a49414d |
| 4.19 | `MAI/ImageMAI.cs · CmFormat` | 未接入 | CM/MAI |
| 4.20 | `MAI/ImageMAI.cs · AmFormat` | 未接入 | AM/MAI |
| 4.21 | `MAI/ImageMAI.cs · MaskFormat` | 未接入 | MSK/MAI |
| 4.22 | `Patisserie/ArcBIN.cs · BinOpener` | 未接入 | BIN/OZ 0x01005A4F |
| 4.23 | `Patisserie/ArcRAW.cs · RawOpener` | `archive.patisserie.raw` | 单帧使用 image.patisserie.raw |
| 4.24 | `Ps1/ImageTIM.cs · TimFormat` | 未接入 | TIM 0x00000010 |
| 4.25 | `Zyx/ArcBDF.cs · BdfOpener` | 未接入 | BDF |
| 4.26 | `Zyx/ImageMTL.cs · MtlFormat` | 未接入 | MTL 0x4154454D |
| 4.27 | `Zyx/ImageSPL.cs · SplFormat` | 未接入 | SPL |
| 4.28 | `Zyx/ImageXMG.cs · XmgFormat` | 未接入 | XMG |

## Wave 10

| 组内编号 | 参考文件与类名 | GalForge 注册 ID | 兼容说明 |
| --- | --- | --- | --- |
| 1.01 | `AdvScripter/ArcPAK.cs · PakOpener` | 未接入 | PAK/MD002 0x3030444D |
| 1.02 | `Cromwell/ArcPAK.cs · GraphicPakOpener` | `archive.cromwell.pak` | Graphic / Voice PackData，zlib 条目 |
| 1.03 | `Cromwell/ArcPAK.cs · OpkOpener` | `archive.cromwell.opk` | VoiceOggPackFile，尾部名称表 |
| 1.04 | `EntExec/ArcCAB.cs · CabOpener` | `archive.entexec.cab` |  |
| 1.05 | `GameSystem/ArcCHR.cs · ChrOpener` | 未接入 | CHR/GAMESYSTEM |
| 1.06 | `GameSystem/ArcCMP.cs · CmpOpener` | 未接入 | CMP |
| 1.07 | `GameSystem/ArcDAT.cs · DatOpener` | 未接入 | DAT/0verflow |
| 1.08 | `GameSystem/ArcPureMail.cs · PmDatOpener` | 未接入 | DAT/PUREMAIL |
| 1.09 | `GameSystem/AudioADP4.cs · Adp4Audio` | 未接入 | ADP4 |
| 1.10 | `GameSystem/ImageALP.cs · AlpFormat` | `image.gamesystem.alp` |  |
| 1.11 | `GameSystem/ImageBGD.cs · BgdFormat` | 未接入 | BGD |
| 1.12 | `GameSystem/ImageCGD.cs · CgdFormat` | 未接入 | CGD |
| 1.13 | `GameSystem/ImageCHR.cs · ChrFormat` | 未接入 | CHR |
| 1.14 | `GameSystem/ImageTEXB.cs · TexbFormat` | `image.gamesystem.texb` |  |
| 1.15 | `Ipac/ArcIPAC.cs · PakOpener` | `archive.ipac.ipac` |  |
| 1.16 | `Ipac/AudioWST.cs · WstAudio` | `audio.ipac.wst` | 封装为 MS-ADPCM WAV |
| 1.17 | `Ipac/ImageIES.cs · IesFormat` | 未接入 | IES 0x32534549 |
| 1.18 | `Ipac/ImageIES.cs · IesRawFormat` | 未接入 | IES/RAW |
| 1.19 | `LunaSoft/ArcPAC.cs · PacOpener` | `archive.lunasoft.paku` | 已有「ぱく」读取器，支持 32 / 64 位相对偏移 |
| 1.20 | `NipponIchi/ArcCASN.cs · CASNOpener` | `archive.nipponichi.casn` | 大端偏移和长度，变长名称 |
| 1.21 | `NipponIchi/ArcPSFS.cs · PSFSOpener` | `archive.nipponichi.psfs` | PS_FS_V1，按标记跳过条目前缀 |
| 1.22 | `NipponIchi/ImageNMT.cs · NmtFormat` | `image.nipponichi.nmt` | nismultitexform，BGRA32 |
| 1.23 | `Origin/ArcDAT.cs · HedDatOpener` | 未接入 | DAT/HED |
| 1.24 | `Origin/ArcGAF.cs · GafOpener` | 未接入 | GAF/ORIGIN |
| 1.25 | `Speed/ArcARC.cs · ArcOpener` | 未接入 | ARC/REC 0xFF |
| 1.26 | `WildBug/ArcWBP.cs · WbpOpener` | 未接入 | WBP 0x46435241 |
| 1.27 | `WildBug/AudioWPN.cs · WpnAudio` | `audio.wildbug.wpn` |  |
| 1.28 | `WildBug/AudioWWA.cs · WwaAudio` | 未接入 | WWA 0x1A585057 |
| 1.29 | `WildBug/ImageWBM.cs · WbmFormat` | 未接入 | WBM 0x1A585057 |
| 2.01 | `ActiveSoft/ArcADPACK.cs · PakOpener` | 未接入 | 旧版短名及语音表，区别于 ADPACK32 |
| 2.02 | `ActiveSoft/ImageEDT.cs · EdtFormat` | 未接入 | EDT 0x5552542e |
| 2.03 | `ActiveSoft/ImageEDT.cs · Ed8Format` | 未接入 | ED8 0x6942382e |
| 2.04 | `AnimeGameSystem/ArcANI.cs · AniOpener` | 未接入 | ANI |
| 2.05 | `AnimeGameSystem/ArcDAT.cs · DatOpener` | 未接入 | DAT/AGS 0x6B636170 |
| 2.06 | `AnimeGameSystem/AudioPCM.cs · PcmAudio` | `audio.animegamesystem.pcm` | WAV 类型 4–7、10–11 |
| 2.07 | `AnimeGameSystem/ImageAinos.cs · CgFormat` | 未接入 | CG |
| 2.08 | `GLib/ArcG.cs · GOpener` | 未接入 | G/GML 0x5F4C4D47 |
| 2.09 | `JamCreation/ArcDAT.cs · DatOpener` | 未接入 | DAT/JAM |
| 2.10 | `JamCreation/ImageDPO.cs · DpoFormat` | 未接入 | DPO 0x69766944 |
| 2.11 | `Macromedia/ArcDXR.cs · DxrOpener` | 未接入 | DXR |
| 2.12 | `Macromedia/ArcSWF.cs · SwfOpener` | 未接入 | SWF |
| 2.13 | `Macromedia/AudioEDIM.cs · EdimAudio` | 未接入 | EDIM 0x40010000 |
| 2.14 | `Macromedia/AudioSND.cs · SndAudio` | 未接入 | SND |
| 2.15 | `Moonhir/ArcFPK.cs · FpkOpener` | 未接入 | FPK 0100，区别于 FPK 2.00 |
| 2.16 | `SoftwareHouseParsley/ArcCG.cs · CgOpener` | 未接入 | DAT/yanepack |
| 2.17 | `SoftwareHouseParsley/ArcCG.cs · CgV1Opener` | 未接入 | CG/PARSLEY/1 |
| 2.18 | `SoftwareHouseParsley/ArcCG2.cs · CgV2Opener` | 未接入 | CG/PARSLEY/2 |
| 2.19 | `SoftwareHouseParsley/ArcCG3.cs · DesertCgOpener` | 未接入 | CG/DESERT |
| 2.20 | `SoftwareHouseParsley/ArcPAC.cs · PacOpener` | `archive.softwarehouseparsley.pac` |  |
| 2.21 | `SoftwareHouseParsley/ArcScn.cs · ScnDatOpener` | `archive.parsley.scn` |  |
| 2.22 | `SoftwareHouseParsley/ArcUCG.cs · UcgOpener` | 未接入 | UCG 0x64 |
| 2.23 | `SoftwareHouseParsley/ImagePCG.cs · PcgFormat` | `image.softwarehouseparsley.pcg` |  |
| 2.24 | `Sohfu/ArcSKA.cs · SkaOpener` | 未接入 | SKA/SOHFU 0x32465049 |
| 2.25 | `Sohfu/ImageDTL.cs · DtlFormat` | 未接入 | DTL/SOHFU 0x5F4C5444 |
| 2.26 | `Sohfu/ImageDTL.cs · DtlcFormat` | 未接入 | DTLC/SOHFU 0x434C5444 |
| 2.27 | `Taskforce/ArcDAT.cs · DatOpener` | `archive.taskforce.dat` |  |
| 2.28 | `Vitamin/ImageMFC.cs · MfcFormat` | 未接入 | MFC 0x0A43464D |
| 2.29 | `Vitamin/ImageSBI.cs · SbiFormat` | 未接入 | SBI 0x0A494253 |
| 3.01 | `AIRNovel/ArcAIR.cs · AirOpener` | 未接入 | AIRNovel 的 ZIP 布局，区别于 Adobe AMF3 |
| 3.02 | `C4/AudioVMD.cs · VmdAudio` | 未接入 | VMD |
| 3.03 | `C4/ImageGD.cs · GdFormat` | 未接入 | GD/C4 0x1A324447 |
| 3.04 | `C4/ImageGD.cs · XexGdFormat` | 未接入 | GD/XEX |
| 3.05 | `CDPA/ArcPACK.cs · PackOpener` | `archive.cdpa.pack` |  |
| 3.06 | `Guyzware/ArcDat.cs · GdpOpener` | 未接入 | DAT/GDP |
| 3.07 | `Hypatia/ArcKogado.cs · PakOpener` | 未接入 | PAK/HyPack 0x61507948 |
| 3.08 | `Hypatia/ArcLPC.cs · LpcOpener` | 未接入 | LPC |
| 3.09 | `Hypatia/ArcLPK.cs · LpkOpener` | `archive.hypatia.lpk` |  |
| 3.10 | `Hypatia/AudioADP.cs · AdpAudio` | 未接入 | ADP/HYPATIA 0x31504441 |
| 3.11 | `Hypatia/ImageLPG.cs · LpgFormat` | `image.hypatia.lpg` |  |
| 3.12 | `Hypatia/ImageLSG.cs · LsgFormat` | `image.hypatia.lsg` | 同名 PAL 或 base.pal，缺失时使用灰度 |
| 3.13 | `Hypatia/ImageWBM.cs · WbmFormat` | `image.hypatia.wbm` | 可选 data.act 调色板 |
| 3.14 | `Nags/ArcNFS.cs · NfsOpener` | 未接入 | NFS |
| 3.15 | `Nags/ImageNGP.cs · NgpFormat` | `image.nags.ngp` |  |
| 3.16 | `Nonono/ArcNPF.cs · NpfOpener` | 未接入 | NPF 0x4B434150 |
| 3.17 | `ScenePlayer/ArcPMA.cs · PmaOpener` | 未接入 | PMA |
| 3.18 | `ScenePlayer/ArcPMX.cs · PmxOpener` | 未接入 | PMX |
| 3.19 | `ScenePlayer/AudioPMW.cs · PmwAudio` | 未接入 | PMW |
| 3.20 | `ScenePlayer/ImagePMP.cs · PmpFormat` | 未接入 | PMP |
| 3.21 | `Tactics/ArcLST.cs · LstOpener` | 未接入 | LST |
| 3.22 | `Tactics/ArcTactics.cs · ArcOpener` | 未接入 | ARC/Tactics 0x54434154 |
| 3.23 | `Tactics/ArcTactics.cs · Arc2Opener` | 未接入 | ARC/Tactics/2 |
| 3.24 | `Tactics/ArcYU.cs · YuOpener` | 未接入 | ARC/Tactics/0 |
| 3.25 | `Tactics/ImageTGF.cs · TgfFormat` | 未接入 | TGF |
| 3.26 | `Ucom/ArcDATA.cs · DataOpener` | 未接入 | DATA/UCOM |
| 3.27 | `Ucom/ArcUK.cs · UkOpener` | `archive.ucom.uk` |  |
| 3.28 | `Ucom/ImageGPC.cs · GpcFormat` | 未接入 | GPC 0x00285047 |
| 4.01 | `AdvSys/ArcAdvSys3.cs · ArcOpener` | `archive.advsys.dat` |  |
| 4.02 | `AdvSys/ArcAdvSysT.cs · FpkOpener` | `archive.advsys.fpk` |  |
| 4.03 | `AdvSys/ArcGR2.cs · Gr2Opener` | `archive.advsys.gr2` |  |
| 4.04 | `AdvSys/ImageGR2.cs · Gr2Format` | 未接入 | GR2 0x5F325247 |
| 4.05 | `AdvSys/ImageGR2.cs · PolaFormat` | 未接入 | GR2/Pola 0x6C6F502A |
| 4.06 | `AdvSys/ImageGWD.cs · GwdFormat` | 未接入 | GWD |
| 4.07 | `Antique/ArcDAT.cs · PakOpener` | `archive.antique.dat` |  |
| 4.08 | `Antique/ImageGPD.cs · GpdFormat` | 未接入 | GPD 0x20445047 |
| 4.09 | `Dvn/ArcDVN.cs · DvnOpener` | 未接入 | DVN 0x424e5644 |
| 4.10 | `Ffa/ArcBlackPackage.cs · DatOpener` | 未接入 | 依赖同名 LST |
| 4.11 | `Ffa/ArcBlackPackage.cs · JDatOpener` | 未接入 | FFA/JDAT |
| 4.12 | `Ffa/ArcFFA.cs · ArcOpener` | `archive.ffa.m2` | M2TYPE_WAV / M2T_BMP / M2T_WORD，尾部目录 |
| 4.13 | `Ffa/AudioWA1.cs · Wa1Audio` | 未接入 | WA1 |
| 4.14 | `Ffa/AudioWA2.cs · Wa2Audio` | 未接入 | WA2 0x4D435041 |
| 4.15 | `Ffa/ImagePT1.cs · Pt1Format` | 未接入 | PT1 |
| 4.16 | `FrontierWorks/ArcPCARC.cs · PcArcOpener` | `archive.frontierworks.pcarc` | 支持子目录和单流 gzip 条目 |
| 4.17 | `FrontierWorks/ImageEXT.cs · ExtFormat` | `image.frontierworks.ext` |  |
| 4.18 | `Ice/ImageIBM.cs · IbmFormat` | 未接入 | IBM/ICE 0x01575054 |
| 4.19 | `Illusion/ArcPP.cs · PpOpener` | 未接入 | PP/ILLUSION 0x5650505B |
| 4.20 | `Illusion/ImageEMA.cs · EmaBmpFormat` | 未接入 | EMA |
| 4.21 | `Illusion/ImageEMA.cs · EmaTgaFormat` | 未接入 | EMA/TGA |
| 4.22 | `Psp/ArcGim.cs · GimFormat` | `image.psp.gim` | 首张图，支持 4 / 8 位索引及 16 / 32 位直接色 |
| 4.23 | `Psp/ArcQPK.cs · PakOpener` | `archive.psp.qpk` | 需要同名 QPI |
| 4.24 | `RPM/ArcARC.cs · ArcOpener` | 未接入 | ARC/RPM |
| 4.25 | `TamaSoft/ArcEPK.cs · PakOpener` | 未接入 | EPK 0x204B5045 |
| 4.26 | `TamaSoft/AudioESD.cs · EsdAudio` | `audio.tamasoft.esd` |  |
| 4.27 | `TamaSoft/ImageBTN.cs · BtnFormat` | `image.tamasoft.btn` |  |
| 4.28 | `TamaSoft/ImageSUR.cs · SurFormat` | `image.tamasoft.sur` |  |
