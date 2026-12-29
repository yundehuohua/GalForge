# 经典引擎格式核对表（Wave 7–10）

本表沿用原始批次的 459 个候选项，以参考文件和类名区分同一扩展名的不同布局。131 项已接入，涉及 66 个引擎目录。328 项仍待核对或实现。未在本轮确认的项目也可能与既有实现重叠，不能直接视作缺失的独立格式。

表中给出 GalForge 注册 ID 的项目可通过对应读取器或解码器访问。接入表示支持所列布局，未承诺覆盖所有变体。回归测试主要使用合成数据。详见[格式说明](FORMATS.md)。

| 批次 | 清单项 | 已接入 | 待核对或实现 |
| --- | ---: | ---: | ---: |
| Wave 7 | 115 | 52 | 63 |
| Wave 8 | 115 | 28 | 87 |
| Wave 9 | 115 | 23 | 92 |
| Wave 10 | 114 | 28 | 86 |

## Wave 7

| 组内编号 | 参考文件与类名 | GalForge 注册 ID | 兼容说明 |
| --- | --- | --- | --- |
| 1.01 | `AdvDx/ArcPKD.cs · PkdOpener` | 待核对 |  |
| 1.02 | `BeF/AudioVZY.cs · VzyAudio` | 待核对 |  |
| 1.03 | `BeF/ImageALO.cs · AloFormat` | 待核对 |  |
| 1.04 | `Edoire/ArcARC.cs · ArcOpener` | `archive.edoire.arc` |  |
| 1.05 | `KScript/ArcKPC.cs · KpcOpener` | 待核对 |  |
| 1.06 | `KScript/ImageKGP.cs · KgpFormat` | 待核对 |  |
| 1.07 | `KScript/ImageKSL.cs · KslFormat` | 待核对 |  |
| 1.08 | `Kitsunemimi/ArcPAK.cs · PakOpener` | `archive.kitsunemimi.pak` |  |
| 1.09 | `Nejii/ArcCDT.cs · CdtOpener` | `archive.nejii.cdt` |  |
| 1.10 | `Nejii/ArcPCD.cs · PcdOpener` | `archive.nejii.pcd` |  |
| 1.11 | `Risa/ImageSYG.cs · SygFormat` | `image.risa.syg` |  |
| 1.12 | `TechnoBrain/ArcIPQ.cs · IpqOpener` | `archive.technobrain.ipq` |  |
| 1.13 | `TechnoBrain/AudioWAPE.cs · WapeAudio` | `audio.technobrain.wape` |  |
| 1.14 | `TechnoBrain/ImageIPF.cs · IpfFormat` | `image.technobrain.ipf` |  |
| 1.15 | `TechnoBrain/ImageIPH.cs · IphFormat` | `image.technobrain.iph` | 仅 16 位 |
| 1.16 | `elf/ArcAi5DAT.cs · DatAI5Opener` | 待核对 |  |
| 1.17 | `elf/ArcAi5Win.cs · ArcAI5Opener` | 待核对 |  |
| 1.18 | `elf/ArcHED.cs · PakOpener` | 待核对 |  |
| 1.19 | `elf/ArcVOL.cs · VolOpener` | `archive.elf.vol` |  |
| 1.20 | `elf/ArcVSD.cs · VsdOpener` | `archive.elf.vsd` |  |
| 1.21 | `elf/ImageG24.cs · G24Format` | `image.elf.g24` |  |
| 1.22 | `elf/ImageG24.cs · Msk16Format` | `image.elf.msk16` |  |
| 1.23 | `elf/ImageGCC.cs · GccFormat` | 待核对 |  |
| 1.24 | `elf/ImageGP8.cs · Gp8Format` | `image.elf.gp8` |  |
| 1.25 | `elf/ImageGP8.cs · MskFormat` | `image.elf.msk` |  |
| 1.26 | `elf/ImageGPH.cs · GphFormat` | 待核对 |  |
| 1.27 | `elf/ImageHIZ.cs · HizFormat` | 待核对 |  |
| 1.28 | `elf/ImageHIZ.cs · HipFormat` | 待核对 |  |
| 1.29 | `elf/ImageRMT.cs · RmtFormat` | `image.elf.rmt` |  |
| 2.01 | `Abogado/ArcDSK.cs · DskOpener` | 待核对 |  |
| 2.02 | `Abogado/ArcPAK.cs · PakOpener` | 待核对 |  |
| 2.03 | `Abogado/AudioADP.cs · AdpAudio` | 待核对 |  |
| 2.04 | `Abogado/ImageKG.cs · KgFormat` | 待核对 |  |
| 2.05 | `DigitalWorks/ArcBIN.cs · BinOpener` | 待核对 |  |
| 2.06 | `DigitalWorks/ArcPAC.cs · PacOpener` | `archive.digitalworks.pac` | 需要同名 HED |
| 2.07 | `DigitalWorks/ArcPACPS2.cs · PacPS2Opener` | `archive.digitalworks.ps2` |  |
| 2.08 | `DigitalWorks/ArcPACsingle.cs · PacSingleOpener` | `archive.digitalworks.lzs` |  |
| 2.09 | `DigitalWorks/ImageTM2.cs · Tim2Format` | 待核对 |  |
| 2.10 | `DigitalWorks/ImageTM2arc.cs · TM2ArkFormat` | 待核对 |  |
| 2.11 | `DigitalWorks/ImageTX.cs · TxFormat` | `image.digitalworks.tx` | 8 / 24 / 32 位 |
| 2.12 | `Entergram/ArcPacV1.cs · PacOpenerV1` | `archive.pac.ver1` | 扩展原有读取器，支持 UTF-8 名称与 48 / 52 字节记录，压缩限 QuickLZ 3 级 |
| 2.13 | `Kaas/ArcKAAS.cs · PdOpener` | 待核对 |  |
| 2.14 | `Kaas/ArcPB.cs · PbOpener` | `archive.kaas.pb` |  |
| 2.15 | `Kaas/AudioKAAS.cs · KaasAudio` | `audio.kaas.kaas` |  |
| 2.16 | `Kaas/ImageKAAS.cs · PicFormat` | 待核对 |  |
| 2.17 | `Macintosh/ImagePICT.cs · PictFormat` | 待核对 |  |
| 2.18 | `Mebius/AudioKOE.cs · KoeAudio` | 待核对 |  |
| 2.19 | `Mebius/ImageMCG.cs · McgFormat` | 待核对 |  |
| 2.20 | `Stack/ArcGPK.cs · GpkOpener` | 待核对 |  |
| 2.21 | `VnEngine/ArcAXR.cs · AxrOpener` | 待核对 |  |
| 2.22 | `VnEngine/ImageZAW.cs · ZawFormat` | `image.vnengine.zaw` |  |
| 2.23 | `Winters/ArcCFP.cs · CfpOpener` | `archive.winters.cfp` |  |
| 2.24 | `Winters/ArcDAT.cs · DatOpener` | `archive.winters.dat` |  |
| 2.25 | `Winters/ArcIFP.cs · IfpOpener` | `archive.winters.ifp` |  |
| 2.26 | `Winters/ArcIFX.cs · IfxOpener` | `archive.winters.ifx` |  |
| 2.27 | `uGOS/ArcDET.cs · DetOpener` | 待核对 |  |
| 2.28 | `uGOS/ImageBMP.cs · DetBmpFormat` | 待核对 |  |
| 2.29 | `uGOS/ImageTXT.cs · TxtFormat` | 待核对 |  |
| 3.01 | `Aims/ArcPACK.cs · PackOpener` | 待核对 |  |
| 3.02 | `Banana/ArcPK.cs · PkOpener` | 待核对 |  |
| 3.03 | `Banana/ImageGEC.cs · GecFormat` | 待核对 |  |
| 3.04 | `Banana/ImageMAG.cs · MagFormat` | 待核对 |  |
| 3.05 | `BlackCyc/ArcGPK.cs · GpkOpener` | 待核对 |  |
| 3.06 | `BlackCyc/ArcVPK.cs · VpkOpener` | 待核对 |  |
| 3.07 | `BlackCyc/AudioVAW.cs · VawAudio` | 待核对 |  |
| 3.08 | `BlackCyc/ImageDWQ.cs · DwqFormat` | 待核对 |  |
| 3.09 | `Dac/ArcDPK.cs · DpkOpener` | 待核对 |  |
| 3.10 | `Dac/ImageDGC.cs · DgcFormat` | 待核对 |  |
| 3.11 | `GScripter/ArcDATA.cs · DataOpener` | 待核对 |  |
| 3.12 | `Maika/ArcBK.cs · BkOpener` | 待核对 |  |
| 3.13 | `Maika/ArcMIK01.cs · MikOpener` | 待核对 |  |
| 3.14 | `Maika/ArcMK2.cs · Mk2Opener` | 待核对 |  |
| 3.15 | `Maika/AudioWV5.cs · Wv5Audio` | 待核对 |  |
| 3.16 | `Mugi/ArcBIN.cs · BinOpener` | `archive.mugi.bin` |  |
| 3.17 | `Otemoto/ArcTLZ.cs · TlzOpener` | `archive.otemoto.tlz` |  |
| 3.18 | `Otemoto/ImageMAG.cs · MagFormat` | 待核对 |  |
| 3.19 | `Primel/ArcPCF.cs · PcfOpener` | 待核对 |  |
| 3.20 | `Primel/AudioWBC.cs · WbcAudio` | 待核对 |  |
| 3.21 | `Primel/ImageGBC.cs · GbcFormat` | 待核对 |  |
| 3.22 | `TechGian/ArcBIN.cs · BinOpener` | 待核对 |  |
| 3.23 | `Triangle/ArcBMX.cs · BmxOpener` | 待核对 |  |
| 3.24 | `Triangle/ArcCGF.cs · CgfOpener` | 待核对 |  |
| 3.25 | `Triangle/ArcDAT.cs · DatOpener` | `archive.triangle.dat` |  |
| 3.26 | `Triangle/ArcIAF.cs · IafOpener` | `archive.triangle.iaf` | 拆分帧，帧内图像编码另计 |
| 3.27 | `Triangle/ArcSUD.cs · SudOpener` | `archive.triangle.sud` |  |
| 3.28 | `Triangle/ImageIAF.cs · IafFormat` | 待核对 |  |
| 3.29 | `Triangle/ImageTRI.cs · TriFormat` | 待核对 |  |
| 4.01 | `Carriere/ArcARC.cs · ArcOpener` | `archive.carriere.arc` |  |
| 4.02 | `Carriere/ArcARC.cs · ScenarioArcOpener` | 待核对 |  |
| 4.03 | `Carriere/ImageCGD.cs · CgdFormat` | `image.carriere.cgd` |  |
| 4.04 | `Cherry/ArcCherry.cs · PakOpener` | 待核对 |  |
| 4.05 | `Cherry/ArcCherry.cs · Pak2Opener` | 待核对 |  |
| 4.06 | `Cherry/ArcMyk.cs · DatOpener` | `archive.cherry.dat` |  |
| 4.07 | `Cherry/ImageGRP.cs · GrpFormat` | 待核对 |  |
| 4.08 | `Cherry/ImageGRP.cs · Grp3Format` | 待核对 |  |
| 4.09 | `Cherry/ImageGRP.cs · GrpEncFormat` | 待核对 |  |
| 4.10 | `ClickTeam/ArcMF.cs · MfOpener` | `archive.clickteam.mfs` |  |
| 4.11 | `Foster/ArcC24.cs · C24Opener` | `archive.foster.c24` | 多帧容器，单帧由图像解码器处理 |
| 4.12 | `Foster/ArcC24.cs · C25Opener` | `archive.foster.c25` | 多帧容器，单帧由图像解码器处理 |
| 4.13 | `Foster/ArcFA2.cs · Fa2Opener` | `archive.foster.fa2` |  |
| 4.14 | `Foster/ImageC24.cs · C24Format` | `image.foster.c24` |  |
| 4.15 | `Foster/ImageC25.cs · C25Format` | `image.foster.c25` |  |
| 4.16 | `HCSystem/ArcPAK.cs · PakOpener` | `archive.hcsystem.pak` | 仅明文目录，支持短名称和 UTF-16 名称 |
| 4.17 | `HCSystem/ImageOPF.cs · OpfFormat` | `image.hcsystem.opf` |  |
| 4.18 | `HSP/ArcDPM.cs · DpmOpener` | 待核对 |  |
| 4.19 | `OneUp/ArcARC.cs · ArcOpener` | `archive.oneup.arc` |  |
| 4.20 | `Strikes/ArcPCK.cs · PckOpener` | 待核对 |  |
| 4.21 | `Strikes/ImageLAG.cs · LagFormat` | `image.strikes.lag` | 仅 24 位，可带独立透明通道 |
| 4.22 | `StudioEgo/ArcEGO.cs · DatOpener` | `archive.ego.dat1` |  |
| 4.23 | `StudioEgo/ArcEGO.cs · OldDatOpener` | `archive.ego.dat0` |  |
| 4.24 | `StudioEgo/ArcPAK0.cs · Pak0Opener` | 待核对 |  |
| 4.25 | `StudioEgo/ImageANT.cs · AntFormat` | `image.ego.ant` |  |
| 4.26 | `SysD/ArcDPK.cs · DpkOpener` | `archive.sysd.dpk` |  |
| 4.27 | `SysD/AudioDWV.cs · DwvAudio` | `audio.sysd.dwv` |  |
| 4.28 | `SysD/ImageDBM.cs · DbmFormat` | `image.sysd.dbm` |  |

## Wave 8

| 组内编号 | 参考文件与类名 | GalForge 注册 ID | 兼容说明 |
| --- | --- | --- | --- |
| 1.01 | `BellDa/ArcDAT.cs · BldOpener` | 待核对 |  |
| 1.02 | `BellDa/AudioPW.cs · PwAudio` | `audio.bellda.pw` |  |
| 1.03 | `BellDa/ImageCP.cs · CpFormat` | 待核对 |  |
| 1.04 | `Ellefin/ArcEPK.cs · EpkOpener` | 待核对 |  |
| 1.05 | `Irrlicht/ArcARK.cs · ArkOpener` | 待核对 |  |
| 1.06 | `Irrlicht/ArcPACK.cs · PackOpener` | `archive.irrlicht.pack` |  |
| 1.07 | `Kurumi/ImageGRA.cs · GraFormat` | 待核对 |  |
| 1.08 | `Masys/ArcMGD.cs · MgdOpener` | 待核对 |  |
| 1.09 | `Masys/ArcMGS.cs · MgsOpener` | 待核对 |  |
| 1.10 | `Masys/ImageAG.cs · AgFormat` | 待核对 |  |
| 1.11 | `Masys/ImageALP.cs · AlpFormat` | `image.masys.alp` |  |
| 1.12 | `Scoop/ArcAPG.cs · ApgOpener` | `archive.scoop.apg` |  |
| 1.13 | `Scoop/ArcGX.cs · GxOpener` | `archive.scoop.gx` |  |
| 1.14 | `Scoop/ImageSCP.cs · ScpFormat` | 待核对 |  |
| 1.15 | `Selene/ArcKCAP.cs · PackOpener` | 待核对 |  |
| 1.16 | `Seraphim/ArcArchAngel.cs · DatOpener` | 待核对 |  |
| 1.17 | `Seraphim/ArcCP3.cs · Cp3Opener` | `archive.seraphim.cp3` | 多帧容器，空槽跳过并保留序号 |
| 1.18 | `Seraphim/ArcMC.cs · McOpener` | `archive.seraphim.mc` |  |
| 1.19 | `Seraphim/ArcSCN.cs · ScnOpener` | 待核对 |  |
| 1.20 | `Seraphim/ArcSCN.cs · Scn95Opener` | 待核对 |  |
| 1.21 | `Seraphim/ArcSeraph.cs · ArchPacOpener` | 待核对 |  |
| 1.22 | `Seraphim/ArcVoice.cs · VoiceDatOpener` | 待核对 |  |
| 1.23 | `Seraphim/ImageCP3.cs · Cp3Format` | `image.seraphim.cp3` |  |
| 1.24 | `Seraphim/ImageSeraph.cs · SeraphCfImage` | 待核对 |  |
| 1.25 | `Seraphim/ImageSeraph.cs · SeraphCtImage` | 待核对 |  |
| 1.26 | `Seraphim/ImageSeraph.cs · SeraphCbImage` | 待核对 |  |
| 1.27 | `Seraphim/ImageSeraph.cs · SeraphCxImage` | 待核对 |  |
| 1.28 | `Succubus/ArcARC.cs · ArcOpener` | `archive.succubus.arc1` |  |
| 1.29 | `Succubus/ImageGH.cs · GhFormat` | 待核对 |  |
| 2.01 | `BlueGale/ArcSNN.cs · SnnOpener` | 待核对 |  |
| 2.02 | `BlueGale/ImageBBM.cs · BbmFormat` | 待核对 |  |
| 2.03 | `BlueGale/ImageZBM.cs · ZbmFormat` | 待核对 |  |
| 2.04 | `BlueGale/VideoAMV.cs · AmvOpener` | 待核对 |  |
| 2.05 | `Dogenzaka/ArcBIN.cs · BinOpener` | 待核对 |  |
| 2.06 | `Dogenzaka/ArcBIN.cs · GamedatOpener` | 待核对 |  |
| 2.07 | `Dogenzaka/ImageRSA.cs · Rc4PngFormat` | 待核对 |  |
| 2.08 | `FamilyAdvSystem/ArcCSAF.cs · CsafOpener` | 待核对 |  |
| 2.09 | `Misc/ArcBIN.cs · BinOpener` | 待核对 |  |
| 2.10 | `Mixwill/ArcARC0.cs · Arc0Opener` | 待核对 |  |
| 2.11 | `Mixwill/ImagePB00.cs · Pb00Format` | 待核对 |  |
| 2.12 | `StudioJikkenshitsu/ArcUMPK.cs · PakOpener` | 待核对 |  |
| 2.13 | `StudioJikkenshitsu/ImageDAT.cs · SpDatFormat` | 待核对 |  |
| 2.14 | `StudioJikkenshitsu/ImageGRC.cs · GrcFormat` | 待核对 |  |
| 2.15 | `StudioJikkenshitsu/ImageGRD.cs · GrdFormat` | 待核对 |  |
| 2.16 | `SuperNekoX/ArcGPC.cs · GpcOpener` | 待核对 |  |
| 2.17 | `Sviu/ArcKLZ.cs · KlzOpener` | 待核对 |  |
| 2.18 | `Sviu/ArcPKZ.cs · PkzOpener` | 待核对 |  |
| 2.19 | `Sviu/AudioKOG.cs · KogAudio` | `audio.sviu.kog` | 提取 Ogg 数据流 |
| 2.20 | `Sviu/AudioKPV.cs · KpvAudio` | 待核对 |  |
| 2.21 | `Sviu/ImageGBP.cs · GbpFormat` | 待核对 |  |
| 2.22 | `Sviu/ImageJBP.cs · JbpFormat` | `image.sviu.jbp` | 复用 JBP 解码，尚缺独立完整样本验证 |
| 2.23 | `Sviu/ImageKBP.cs · KbpFormat` | `image.sviu.kbp` |  |
| 2.24 | `Sviu/VideoMOV.cs · MovOpener` | 待核对 |  |
| 2.25 | `Tmr-Hiro/ArcPAC.cs · PacOpener` | 待核对 |  |
| 2.26 | `Tmr-Hiro/AudioTmr.cs · TmrHiroAudio` | `audio.tmrhiro.tmr` |  |
| 2.27 | `Tmr-Hiro/ImageGRD.cs · GrdFormat` | 待核对 |  |
| 2.28 | `YaneSDK/ArcDAT.cs · PakOpener` | 待核对 |  |
| 2.29 | `YaneSDK/ArcHibiki.cs · HDatOpener` | 待核对 |  |
| 3.01 | `Ads/ArcPAC.cs · PacOpener` | 待核对 |  |
| 3.02 | `Ads/ArcPOG.cs · PogOpener` | 待核对 |  |
| 3.03 | `Apricot/ArcDAT.cs · Mpf2Opener` | 待核对 |  |
| 3.04 | `Bruns/AudioUM3.cs · Um3Audio` | 待核对 |  |
| 3.05 | `Bruns/ImageEENC.cs · EencFormat` | 待核对 |  |
| 3.06 | `Groover/ArcPCG.cs · DatOpener` | 待核对 |  |
| 3.07 | `Lambda/ArcCLS.cs · ClsOpener` | `archive.lambda.cls` |  |
| 3.08 | `Lambda/ArcLAX.cs · LaxOpener` | 待核对 |  |
| 3.09 | `Lambda/ImageCLS.cs · ClsFormat` | 待核对 |  |
| 3.10 | `MyAdv/ArcPAC.cs · PacOpener` | `archive.myadv.pac` |  |
| 3.11 | `NekoSDK/ArcDAT.cs · DatOpener` | 待核对 |  |
| 3.12 | `NekoSDK/ArcPAK.cs · PakOpener` | 待核对 |  |
| 3.13 | `Slg/ArcSPD.cs · SpdOpener` | `archive.slg.spd` | 需要同名 SPL |
| 3.14 | `Slg/ArcSZS.cs · SzsOpener` | 待核对 |  |
| 3.15 | `Slg/AudioVOI.cs · VoiAudio` | 待核对 |  |
| 3.16 | `Slg/ImageALB.cs · AlbFormat` | 待核对 |  |
| 3.17 | `Slg/ImageTIG.cs · TigFormat` | 待核对 |  |
| 3.18 | `Slg/ImageTIG.cs · TicFormat` | 待核对 |  |
| 3.19 | `Slg/ImageTIM.cs · TimFormat` | 待核对 |  |
| 3.20 | `UMeSoft/ArcMGX.cs · MgxOpener` | 待核对 |  |
| 3.21 | `UMeSoft/ArcMGX.cs · MgxFormat` | 待核对 |  |
| 3.22 | `UMeSoft/ArcPK.cs · PkOpener` | 待核对 |  |
| 3.23 | `UMeSoft/ImageGRX.cs · GrxFormat` | 待核对 |  |
| 3.24 | `UMeSoft/ImageGRX.cs · SgxFormat` | 待核对 |  |
| 3.25 | `Valkyria/ArcAM2.cs · Am2Opener` | `archive.valkyria.am2` |  |
| 3.26 | `Valkyria/ArcDAT.cs · DatOpener` | 待核对 |  |
| 3.27 | `Valkyria/ImageMAL.cs · MalFormat` | `image.valkyria.mal` |  |
| 3.28 | `Valkyria/ImageMG2.cs · Mg2Format` | 待核对 |  |
| 3.29 | `VnSystem/ArcVFS.cs · VfsOpener` | `archive.vnsystem.vfs` |  |
| 4.01 | `Ail/ArcAil.cs · DatOpener` | 待核对 |  |
| 4.02 | `Ail/ArcLNK2.cs · Lnk2Opener` | 待核对 |  |
| 4.03 | `Ankh/ArcDAT.cs · DatOpener` | `archive.ankh.dat` |  |
| 4.04 | `Ankh/ArcGRP.cs · GrpOpener` | 待核对 |  |
| 4.05 | `Ankh/AudioPCM.cs · IceAudio` | `audio.ankh.pcm` |  |
| 4.06 | `Ankh/ImageGPD.cs · GpdFormat` | `image.ankh.gpd` |  |
| 4.07 | `Ankh/ImageMSK.cs · MskFormat` | `image.ankh.msk` |  |
| 4.08 | `Artdink/ArcDAT.cs · DatOpener` | 待核对 |  |
| 4.09 | `Artdink/ImageAGI.cs · AgiFormat` | `image.artdink.agi` | 首张纹理 |
| 4.10 | `Artdink/ImageFAC.cs · FacFormat` | `image.artdink.fac` | 特征查找受探测预算限制 |
| 4.11 | `Artdink/ImageTAG.cs · TagFormat` | `image.artdink.tag` |  |
| 4.12 | `Artdink/ImageTEX.cs · TexFormat` | `image.artdink.tex` |  |
| 4.13 | `Artdink/ImageTXF.cs · TxfFormat` | `image.artdink.txf` |  |
| 4.14 | `DaiSystem/ArcPAC.cs · PacOpener` | 待核对 |  |
| 4.15 | `DenSDK/ArcDAF.cs · Daf1Opener` | 待核对 |  |
| 4.16 | `DenSDK/ArcDAF.cs · Daf2Opener` | 待核对 |  |
| 4.17 | `Headlock/ArcDAT.cs · DatOpener` | 待核对 |  |
| 4.18 | `LiveMaker/ArcGALX.cs · GalXOpener` | 待核对 |  |
| 4.19 | `LiveMaker/ArcVF.cs · VffOpener` | 待核对 |  |
| 4.20 | `LiveMaker/ImageGAL.cs · GalFormat` | 待核对 |  |
| 4.21 | `LiveMaker/ImageGALX.cs · GalXFormat` | 待核对 |  |
| 4.22 | `PalmTree/ArcAR.cs · ArcOpener` | 待核对 |  |
| 4.23 | `Pandora/ArcPBX.cs · PbxOpener` | 待核对 |  |
| 4.24 | `Pandora/ImageXL24.cs · Xl24Format` | 待核对 |  |
| 4.25 | `Youkai/ArcDAT.cs · GrpDatOpener` | 待核对 |  |
| 4.26 | `Youkai/ArcDAT.cs · DatOpener` | 待核对 |  |
| 4.27 | `Youkai/ArcDAT.cs · SoundDatOpener` | 待核对 |  |
| 4.28 | `Youkai/ArcDAT.cs · VoiceDatOpener` | 待核对 |  |

## Wave 9

| 组内编号 | 参考文件与类名 | GalForge 注册 ID | 兼容说明 |
| --- | --- | --- | --- |
| 1.01 | `EmonEngine/ArcEME.cs · EmeOpener` | 待核对 |  |
| 1.02 | `Eternity/ArcGLNK.cs · GlnkOpener` | `archive.eternity.glnk` |  |
| 1.03 | `Eternity/ArcMiris.cs · DatOpener` | 待核对 |  |
| 1.04 | `Eternity/ImageSGF.cs · SgfFormat` | 待核对 |  |
| 1.05 | `Ism/ArcISA.cs · IsaOpener` | 待核对 |  |
| 1.06 | `Ism/ImageISG.cs · IsgFormat` | 待核对 |  |
| 1.07 | `Littlewitch/ArcDAT.cs · DatOpener` | 待核对 |  |
| 1.08 | `MicroVision/ArcARC.cs · ArcOpener` | 待核对 |  |
| 1.09 | `MicroVision/ArcGSD.cs · GsdOpener` | `archive.microvision.gsd` |  |
| 1.10 | `MicroVision/AudioIKM.cs · IkmAudio` | `audio.microvision.ikm` | 提取 Ogg 数据流 |
| 1.11 | `MicroVision/ImageGPC.cs · GpcFormat` | `image.microvision.gpc` | 仅 0x2000 分支 |
| 1.12 | `ScrPlayer/ArcPAK.cs · PakOpener` | 待核对 |  |
| 1.13 | `ScrPlayer/ImageI.cs · Img2Format` | 待核对 |  |
| 1.14 | `ScrPlayer/ImageIMG.cs · ImgFormat` | 待核对 |  |
| 1.15 | `SideB/ArcDAT.cs · DatOpener` | 待核对 |  |
| 1.16 | `Tanaka/ArcARC0.cs · Arc0Opener` | `archive.tanaka.arc0` |  |
| 1.17 | `Tanaka/ArcARCG.cs · ArcGOpener` | 待核对 |  |
| 1.18 | `Tanaka/ArcBMX.cs · BmxOpener` | `archive.tanaka.bmx` |  |
| 1.19 | `Tanaka/ArcMBF.cs · MbfOpener` | `archive.tanaka.mbf` |  |
| 1.20 | `Tanaka/ArcSMV.cs · SmvOpener` | 待核对 |  |
| 1.21 | `Tanaka/ArcVPK.cs · VpkOpener` | `archive.tanaka.vpk` |  |
| 1.22 | `Tanaka/ArcWRC.cs · WrcOpener` | `archive.tanaka.wvx` |  |
| 1.23 | `Tanaka/ArcWSM.cs · Wsm2Opener` | 待核对 |  |
| 1.24 | `Tanaka/ArcWSM.cs · Wsm0Opener` | 待核对 |  |
| 1.25 | `Tanaka/ArcWSM.cs · Wsm1Opener` | 待核对 |  |
| 1.26 | `Tanaka/ArcWSM.cs · Wsm4Opener` | 待核对 |  |
| 1.27 | `Tanaka/ImageBC.cs · BcFormat` | 待核对 |  |
| 1.28 | `TanukiSoft/ArcTAC.cs · TacOpener` | 待核对 |  |
| 1.29 | `TanukiSoft/ImageAF.cs · AmapFormat` | `image.tanukisoft.af` |  |
| 2.01 | `CsWare/ArcARC2.cs · Arc2Opener` | 待核对 |  |
| 2.02 | `CsWare/ArcDAT.cs · PakOpener` | 待核对 |  |
| 2.03 | `CsWare/ArcPCS.cs · PcsOpener` | 待核对 |  |
| 2.04 | `CsWare/AudioAF2.cs · Af2Audio` | 待核对 |  |
| 2.05 | `CsWare/ImageB5.cs · B5Format` | 待核对 |  |
| 2.06 | `CsWare/ImageBPC.cs · BpcFormat` | 待核对 |  |
| 2.07 | `CsWare/ImageGDT.cs · GdtFormat` | 待核对 |  |
| 2.08 | `Fog/ArcDAT.cs · DatOpener` | 待核对 |  |
| 2.09 | `Mnp/ArcMMA.cs · MmaOpener` | 待核对 |  |
| 2.10 | `MokoPro/CompressedFile.cs · NNNNBmpFormat` | 待核对 |  |
| 2.11 | `MokoPro/CompressedFile.cs · NNNNOggAudio` | 待核对 |  |
| 2.12 | `MokoPro/CompressedFile.cs · NNNNOpener` | 待核对 |  |
| 2.13 | `Morning/ArcPAK.cs · PakOpener` | 待核对 |  |
| 2.14 | `Morning/ArcTTD.cs · TtdOpener` | 待核对 |  |
| 2.15 | `Musica/ArcANI.cs · AniOpener` | `archive.musica.ani` | 各帧导出为 PNG，不保留动画时间轴 |
| 2.16 | `Musica/ArcMIP.cs · MipOpener` | 待核对 |  |
| 2.17 | `Musica/ArcPAK.cs · PakOpener` | 待核对 |  |
| 2.18 | `Musica/ArcPAZ.cs · PazOpener` | 待核对 |  |
| 2.19 | `Musica/ArcSQZ.cs · SqzOpener` | `archive.musica.sqz` | 各帧导出为 PNG，不保留动画时间轴 |
| 2.20 | `Tail/ArcCAF.cs · CafOpener` | 待核对 |  |
| 2.21 | `Tail/ArcPKG.cs · PkgOpener` | `archive.tail.pkg` |  |
| 2.22 | `Tail/ImageCFP.cs · CfpFormat` | 待核对 |  |
| 2.23 | `Tail/ImageCFP.cs · Cfp2Format` | 待核对 |  |
| 2.24 | `Tamamo/ArcPCK.cs · PckOpener` | 待核对 |  |
| 2.25 | `TopCat/ArcTCD1.cs · Tcd1Opener` | 待核对 |  |
| 2.26 | `TopCat/ArcTCD3.cs · TcdOpener` | 待核对 |  |
| 2.27 | `TopCat/ImageSPD.cs · SpdFormat` | 待核对 |  |
| 2.28 | `aNCHOR/ArcFPD.cs · FpdOpener` | 待核对 |  |
| 2.29 | `aNCHOR/AudioFCD.cs · FcdAudio` | 待核对 |  |
| 3.01 | `Actgs/ArcCG.cs · CgOpener` | 待核对 |  |
| 3.02 | `Actgs/ArcCG.cs · ArcCgOpener` | 待核对 |  |
| 3.03 | `Actgs/ArcDAT.cs · DatOpener` | 待核对 |  |
| 3.04 | `Actgs/ImagePB6.cs · Pb6Format` | 待核对 |  |
| 3.05 | `AdvRun/ArcARD.cs · ArdOpener` | 待核对 |  |
| 3.06 | `AdvRun/ImagePIZ.cs · PizFormat` | `image.advrun.piz` |  |
| 3.07 | `Bonk/ArcPACK.cs · PackOpener` | 待核对 |  |
| 3.08 | `ComicPlayer/ArcCP3.cs · Cp3Opener` | 待核对 |  |
| 3.09 | `ComicPlayer/ArcCPF.cs · CpfOpener` | 待核对 |  |
| 3.10 | `Gss/ArcARC.cs · LsdOpener` | 待核对 |  |
| 3.11 | `Hexenhaus/ArcARCC.cs · ArcOpener` | 待核对 |  |
| 3.12 | `Hexenhaus/ArcODIO.cs · BinOpener` | 待核对 |  |
| 3.13 | `Hexenhaus/ArcWAG.cs · WagOpener` | 待核对 |  |
| 3.14 | `Hexenhaus/ArcWAG.cs · ImgdFormat` | 待核对 |  |
| 3.15 | `Marble/ArcDNS.cs · DnsOpener` | 待核对 |  |
| 3.16 | `Marble/ArcMBL.cs · MblOpener` | 待核对 |  |
| 3.17 | `Marble/ArcMBL.cs · GraMblOpener` | 待核对 |  |
| 3.18 | `Marble/AudioWADY.cs · WadyAudio` | 待核对 |  |
| 3.19 | `Marble/ImagePRS.cs · PrsFormat` | 待核对 |  |
| 3.20 | `Marble/ImageYP.cs · YpFormat` | 待核对 |  |
| 3.21 | `Marble/VideoANIM.cs · AnimOpener` | 待核对 |  |
| 3.22 | `NekoNyan/ArcDAT.cs · NekoNyanDATOpenerV1` | 待核对 |  |
| 3.23 | `Nekopunch/ArcPAK.cs · PakOpener` | `archive.nekopunch.pak` |  |
| 3.24 | `Nekopunch/ImagePBM.cs · PbmFormat` | `image.nekopunch.pbm` |  |
| 3.25 | `VnMaker/ArcZIP.cs · ZipOpener` | 待核对 |  |
| 3.26 | `VnMaker/AudioMP3.cs · AudioMP3` | 待核对 |  |
| 3.27 | `VnMaker/AudioOGG.cs · AudioOGG` | 待核对 |  |
| 3.28 | `VnMaker/ImagePNG.cs · PngFormat` | 待核对 |  |
| 3.29 | `YuukiNovel/ArcYuuki.cs · YuukiOpener` | 待核对 |  |
| 4.01 | `Abel/ArcARC.cs · ArcOpener` | 待核对 |  |
| 4.02 | `Abel/ArcBIN.cs · FilepakOpener` | `archive.abel.bin` |  |
| 4.03 | `Abel/ArcFPK.cs · FpkOpener` | `archive.abel.fpk` |  |
| 4.04 | `Abel/ImageCBF.cs · CbfFormat` | 待核对 |  |
| 4.05 | `Abel/ImageGPS.cs · GpsFormat` | 待核对 |  |
| 4.06 | `Amaterasu/ArcAMI.cs · AmiOpener` | 待核对 |  |
| 4.07 | `Amaterasu/ImageGRP.cs · GrpFormat` | `image.amaterasu.grp` |  |
| 4.08 | `Aoi/ArcBOX.cs · BoxOpener` | 待核对 |  |
| 4.09 | `Aoi/ArcBOX.cs · AoiMyOpener` | 待核对 |  |
| 4.10 | `Aoi/ArcBOX.cs · AoiMyUnicodeOpener` | 待核对 |  |
| 4.11 | `Aoi/ArcVFS.cs · VfsOpener` | `archive.aoi.vfs` | VF / VL，压缩标记条目按原始字节导出 |
| 4.12 | `Aoi/AudioAOG.cs · AogAudio` | `audio.aoi.aog` | 提取 Ogg 数据流 |
| 4.13 | `Aoi/ImageAGF.cs · AgfFormat` | 待核对 |  |
| 4.14 | `DjSystem/ArcDAT.cs · DatOpener` | 待核对 |  |
| 4.15 | `Emic/ArcPACK.cs · PacOpener` | 待核对 |  |
| 4.16 | `Emic/ImageMWP.cs · MwpFormat` | `image.emic.mwp` |  |
| 4.17 | `Hecate/ArcDAT.cs · DatOpener` | 待核对 |  |
| 4.18 | `MAI/ArcMAI.cs · ArcOpener` | 待核对 |  |
| 4.19 | `MAI/ImageMAI.cs · CmFormat` | 待核对 |  |
| 4.20 | `MAI/ImageMAI.cs · AmFormat` | 待核对 |  |
| 4.21 | `MAI/ImageMAI.cs · MaskFormat` | 待核对 |  |
| 4.22 | `Patisserie/ArcBIN.cs · BinOpener` | 待核对 |  |
| 4.23 | `Patisserie/ArcRAW.cs · RawOpener` | `archive.patisserie.raw` | 单帧使用 image.patisserie.raw |
| 4.24 | `Ps1/ImageTIM.cs · TimFormat` | 待核对 |  |
| 4.25 | `Zyx/ArcBDF.cs · BdfOpener` | 待核对 |  |
| 4.26 | `Zyx/ImageMTL.cs · MtlFormat` | 待核对 |  |
| 4.27 | `Zyx/ImageSPL.cs · SplFormat` | 待核对 |  |
| 4.28 | `Zyx/ImageXMG.cs · XmgFormat` | 待核对 |  |

## Wave 10

| 组内编号 | 参考文件与类名 | GalForge 注册 ID | 兼容说明 |
| --- | --- | --- | --- |
| 1.01 | `AdvScripter/ArcPAK.cs · PakOpener` | 待核对 |  |
| 1.02 | `Cromwell/ArcPAK.cs · GraphicPakOpener` | 待核对 |  |
| 1.03 | `Cromwell/ArcPAK.cs · OpkOpener` | 待核对 |  |
| 1.04 | `EntExec/ArcCAB.cs · CabOpener` | `archive.entexec.cab` |  |
| 1.05 | `GameSystem/ArcCHR.cs · ChrOpener` | 待核对 |  |
| 1.06 | `GameSystem/ArcCMP.cs · CmpOpener` | 待核对 |  |
| 1.07 | `GameSystem/ArcDAT.cs · DatOpener` | 待核对 |  |
| 1.08 | `GameSystem/ArcPureMail.cs · PmDatOpener` | 待核对 |  |
| 1.09 | `GameSystem/AudioADP4.cs · Adp4Audio` | 待核对 |  |
| 1.10 | `GameSystem/ImageALP.cs · AlpFormat` | `image.gamesystem.alp` |  |
| 1.11 | `GameSystem/ImageBGD.cs · BgdFormat` | 待核对 |  |
| 1.12 | `GameSystem/ImageCGD.cs · CgdFormat` | 待核对 |  |
| 1.13 | `GameSystem/ImageCHR.cs · ChrFormat` | 待核对 |  |
| 1.14 | `GameSystem/ImageTEXB.cs · TexbFormat` | `image.gamesystem.texb` |  |
| 1.15 | `Ipac/ArcIPAC.cs · PakOpener` | `archive.ipac.ipac` |  |
| 1.16 | `Ipac/AudioWST.cs · WstAudio` | `audio.ipac.wst` | 封装为 MS-ADPCM WAV |
| 1.17 | `Ipac/ImageIES.cs · IesFormat` | 待核对 |  |
| 1.18 | `Ipac/ImageIES.cs · IesRawFormat` | 待核对 |  |
| 1.19 | `LunaSoft/ArcPAC.cs · PacOpener` | 待核对 |  |
| 1.20 | `NipponIchi/ArcCASN.cs · CASNOpener` | 待核对 |  |
| 1.21 | `NipponIchi/ArcPSFS.cs · PSFSOpener` | 待核对 |  |
| 1.22 | `NipponIchi/ImageNMT.cs · NmtFormat` | 待核对 |  |
| 1.23 | `Origin/ArcDAT.cs · HedDatOpener` | 待核对 |  |
| 1.24 | `Origin/ArcGAF.cs · GafOpener` | 待核对 |  |
| 1.25 | `Speed/ArcARC.cs · ArcOpener` | 待核对 |  |
| 1.26 | `WildBug/ArcWBP.cs · WbpOpener` | 待核对 |  |
| 1.27 | `WildBug/AudioWPN.cs · WpnAudio` | `audio.wildbug.wpn` |  |
| 1.28 | `WildBug/AudioWWA.cs · WwaAudio` | 待核对 |  |
| 1.29 | `WildBug/ImageWBM.cs · WbmFormat` | 待核对 |  |
| 2.01 | `ActiveSoft/ArcADPACK.cs · PakOpener` | 待核对 |  |
| 2.02 | `ActiveSoft/ImageEDT.cs · EdtFormat` | 待核对 |  |
| 2.03 | `ActiveSoft/ImageEDT.cs · Ed8Format` | 待核对 |  |
| 2.04 | `AnimeGameSystem/ArcANI.cs · AniOpener` | 待核对 |  |
| 2.05 | `AnimeGameSystem/ArcDAT.cs · DatOpener` | 待核对 |  |
| 2.06 | `AnimeGameSystem/AudioPCM.cs · PcmAudio` | 待核对 |  |
| 2.07 | `AnimeGameSystem/ImageAinos.cs · CgFormat` | 待核对 |  |
| 2.08 | `GLib/ArcG.cs · GOpener` | 待核对 |  |
| 2.09 | `JamCreation/ArcDAT.cs · DatOpener` | 待核对 |  |
| 2.10 | `JamCreation/ImageDPO.cs · DpoFormat` | 待核对 |  |
| 2.11 | `Macromedia/ArcDXR.cs · DxrOpener` | 待核对 |  |
| 2.12 | `Macromedia/ArcSWF.cs · SwfOpener` | 待核对 |  |
| 2.13 | `Macromedia/AudioEDIM.cs · EdimAudio` | 待核对 |  |
| 2.14 | `Macromedia/AudioSND.cs · SndAudio` | 待核对 |  |
| 2.15 | `Moonhir/ArcFPK.cs · FpkOpener` | 待核对 |  |
| 2.16 | `SoftwareHouseParsley/ArcCG.cs · CgOpener` | 待核对 |  |
| 2.17 | `SoftwareHouseParsley/ArcCG.cs · CgV1Opener` | 待核对 |  |
| 2.18 | `SoftwareHouseParsley/ArcCG2.cs · CgV2Opener` | 待核对 |  |
| 2.19 | `SoftwareHouseParsley/ArcCG3.cs · DesertCgOpener` | 待核对 |  |
| 2.20 | `SoftwareHouseParsley/ArcPAC.cs · PacOpener` | `archive.softwarehouseparsley.pac` |  |
| 2.21 | `SoftwareHouseParsley/ArcScn.cs · ScnDatOpener` | `archive.parsley.scn` |  |
| 2.22 | `SoftwareHouseParsley/ArcUCG.cs · UcgOpener` | 待核对 |  |
| 2.23 | `SoftwareHouseParsley/ImagePCG.cs · PcgFormat` | `image.softwarehouseparsley.pcg` |  |
| 2.24 | `Sohfu/ArcSKA.cs · SkaOpener` | 待核对 |  |
| 2.25 | `Sohfu/ImageDTL.cs · DtlFormat` | 待核对 |  |
| 2.26 | `Sohfu/ImageDTL.cs · DtlcFormat` | 待核对 |  |
| 2.27 | `Taskforce/ArcDAT.cs · DatOpener` | `archive.taskforce.dat` |  |
| 2.28 | `Vitamin/ImageMFC.cs · MfcFormat` | 待核对 |  |
| 2.29 | `Vitamin/ImageSBI.cs · SbiFormat` | 待核对 |  |
| 3.01 | `AIRNovel/ArcAIR.cs · AirOpener` | 待核对 |  |
| 3.02 | `C4/AudioVMD.cs · VmdAudio` | 待核对 |  |
| 3.03 | `C4/ImageGD.cs · GdFormat` | 待核对 |  |
| 3.04 | `C4/ImageGD.cs · XexGdFormat` | 待核对 |  |
| 3.05 | `CDPA/ArcPACK.cs · PackOpener` | `archive.cdpa.pack` |  |
| 3.06 | `Guyzware/ArcDat.cs · GdpOpener` | 待核对 |  |
| 3.07 | `Hypatia/ArcKogado.cs · PakOpener` | 待核对 |  |
| 3.08 | `Hypatia/ArcLPC.cs · LpcOpener` | 待核对 |  |
| 3.09 | `Hypatia/ArcLPK.cs · LpkOpener` | `archive.hypatia.lpk` |  |
| 3.10 | `Hypatia/AudioADP.cs · AdpAudio` | 待核对 |  |
| 3.11 | `Hypatia/ImageLPG.cs · LpgFormat` | `image.hypatia.lpg` |  |
| 3.12 | `Hypatia/ImageLSG.cs · LsgFormat` | `image.hypatia.lsg` | 同名 PAL 或 base.pal，缺失时使用灰度 |
| 3.13 | `Hypatia/ImageWBM.cs · WbmFormat` | `image.hypatia.wbm` | 可选 data.act 调色板 |
| 3.14 | `Nags/ArcNFS.cs · NfsOpener` | 待核对 |  |
| 3.15 | `Nags/ImageNGP.cs · NgpFormat` | `image.nags.ngp` |  |
| 3.16 | `Nonono/ArcNPF.cs · NpfOpener` | 待核对 |  |
| 3.17 | `ScenePlayer/ArcPMA.cs · PmaOpener` | 待核对 |  |
| 3.18 | `ScenePlayer/ArcPMX.cs · PmxOpener` | 待核对 |  |
| 3.19 | `ScenePlayer/AudioPMW.cs · PmwAudio` | 待核对 |  |
| 3.20 | `ScenePlayer/ImagePMP.cs · PmpFormat` | 待核对 |  |
| 3.21 | `Tactics/ArcLST.cs · LstOpener` | 待核对 |  |
| 3.22 | `Tactics/ArcTactics.cs · ArcOpener` | 待核对 |  |
| 3.23 | `Tactics/ArcTactics.cs · Arc2Opener` | 待核对 |  |
| 3.24 | `Tactics/ArcYU.cs · YuOpener` | 待核对 |  |
| 3.25 | `Tactics/ImageTGF.cs · TgfFormat` | 待核对 |  |
| 3.26 | `Ucom/ArcDATA.cs · DataOpener` | 待核对 |  |
| 3.27 | `Ucom/ArcUK.cs · UkOpener` | `archive.ucom.uk` |  |
| 3.28 | `Ucom/ImageGPC.cs · GpcFormat` | 待核对 |  |
| 4.01 | `AdvSys/ArcAdvSys3.cs · ArcOpener` | `archive.advsys.dat` |  |
| 4.02 | `AdvSys/ArcAdvSysT.cs · FpkOpener` | `archive.advsys.fpk` |  |
| 4.03 | `AdvSys/ArcGR2.cs · Gr2Opener` | `archive.advsys.gr2` |  |
| 4.04 | `AdvSys/ImageGR2.cs · Gr2Format` | 待核对 |  |
| 4.05 | `AdvSys/ImageGR2.cs · PolaFormat` | 待核对 |  |
| 4.06 | `AdvSys/ImageGWD.cs · GwdFormat` | 待核对 |  |
| 4.07 | `Antique/ArcDAT.cs · PakOpener` | `archive.antique.dat` |  |
| 4.08 | `Antique/ImageGPD.cs · GpdFormat` | 待核对 |  |
| 4.09 | `Dvn/ArcDVN.cs · DvnOpener` | 待核对 |  |
| 4.10 | `Ffa/ArcBlackPackage.cs · DatOpener` | 待核对 |  |
| 4.11 | `Ffa/ArcBlackPackage.cs · JDatOpener` | 待核对 |  |
| 4.12 | `Ffa/ArcFFA.cs · ArcOpener` | 待核对 |  |
| 4.13 | `Ffa/AudioWA1.cs · Wa1Audio` | 待核对 |  |
| 4.14 | `Ffa/AudioWA2.cs · Wa2Audio` | 待核对 |  |
| 4.15 | `Ffa/ImagePT1.cs · Pt1Format` | 待核对 |  |
| 4.16 | `FrontierWorks/ArcPCARC.cs · PcArcOpener` | `archive.frontierworks.pcarc` | 支持子目录和单流 gzip 条目 |
| 4.17 | `FrontierWorks/ImageEXT.cs · ExtFormat` | `image.frontierworks.ext` |  |
| 4.18 | `Ice/ImageIBM.cs · IbmFormat` | 待核对 |  |
| 4.19 | `Illusion/ArcPP.cs · PpOpener` | 待核对 |  |
| 4.20 | `Illusion/ImageEMA.cs · EmaBmpFormat` | 待核对 |  |
| 4.21 | `Illusion/ImageEMA.cs · EmaTgaFormat` | 待核对 |  |
| 4.22 | `Psp/ArcGim.cs · GimFormat` | `image.psp.gim` | 首张图，支持 4 / 8 位索引及 16 / 32 位直接色 |
| 4.23 | `Psp/ArcQPK.cs · PakOpener` | `archive.psp.qpk` | 需要同名 QPI |
| 4.24 | `RPM/ArcARC.cs · ArcOpener` | 待核对 |  |
| 4.25 | `TamaSoft/ArcEPK.cs · PakOpener` | 待核对 |  |
| 4.26 | `TamaSoft/AudioESD.cs · EsdAudio` | `audio.tamasoft.esd` |  |
| 4.27 | `TamaSoft/ImageBTN.cs · BtnFormat` | `image.tamasoft.btn` |  |
| 4.28 | `TamaSoft/ImageSUR.cs · SurFormat` | `image.tamasoft.sur` |  |
