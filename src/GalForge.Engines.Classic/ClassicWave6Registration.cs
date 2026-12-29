namespace GalForge.Engines.Classic;

internal static class ClassicWave6Registration
{
    public static void RegisterMagic(Action<IArchiveFormat> addArchive)
    {
        // Batch 1 (11)
        addArchive(new AstArcArchiveFormat());
        addArchive(new IksNpsrArchiveFormat());
        addArchive(new SystemEpsilonPackDatArchiveFormat());
        addArchive(new SPackArchiveFormat());
        addArchive(new ArtemisMjaArchiveFormat());
        addArchive(new BishopPkArchiveFormat());
        addArchive(new CatSystemBinV1ArchiveFormat());
        addArchive(new CatSystemDatArchiveFormat());
        addArchive(new CatSystemPidaV1ArchiveFormat());
        addArchive(new CircusVcPakArchiveFormat());
        addArchive(new PvnsPbzArchiveFormat());

        // Batch 2 (7)
        addArchive(new BlackRainbowCcfArchiveFormat());
        addArchive(new BlackRainbowDxPackArchiveFormat());
        addArchive(new BlackRainbowSpPakArchiveFormat());
        addArchive(new Fc01Mrg0ArchiveFormat());
        addArchive(new Fc01ScxaArchiveFormat());
        addArchive(new FavoriteAcpxpkArchiveFormat());
        addArchive(new FrontWingFgArchiveFormat());

        // Batch 3 (4)
        addArchive(new GsWinSymbolDatArchiveFormat());
        addArchive(new GswSysArchiveFormat());
        addArchive(new IvoryPxArchiveFormat());
        addArchive(new KiriKiriXpkArchiveFormat());

        // Batch 4 (9)
        addArchive(new LeafAmArchiveFormat());
        addArchive(new LeafAr2ArchiveFormat());
        addArchive(new LeafPackArchiveFormat());
        addArchive(new LeafSdatArchiveFormat());
        addArchive(new LeafTexArchiveFormat());
        addArchive(new MagesGtfArchiveFormat());
        addArchive(new MalieLibUArchiveFormat());
        addArchive(new NekoPackItaArchiveFormat());
        addArchive(new NexasTpfArchiveFormat());

        // Batch 5 (10)
        addArchive(new PaletteChrArchiveFormat());
        addArchive(new QlieAbmpArchiveFormat());
        addArchive(new QlieAbmp7ArchiveFormat());
        addArchive(new Sas5Sec5ArchiveFormat());
        addArchive(new Sas5Sep5ArchiveFormat());
        addArchive(new ShiinaRioWar0ArchiveFormat());
        addArchive(new SoftpalVafsArchiveFormat());
        addArchive(new XuseWagArchiveFormat());
        addArchive(new XuseMikoArchiveFormat());
        addArchive(new XuseKotoriArchiveFormat());
    }

    public static void RegisterStructural(Action<IArchiveFormat> addArchive)
    {
        // Batch 1 (7)
        addArchive(new AvcDatArchiveFormat());
        addArchive(new AzSysEncryptedArchiveFormat());
        addArchive(new AzSysIsaacArchiveFormat());
        addArchive(new AdobeAirArchiveFormat());
        addArchive(new CircusDatArchiveFormat());
        addArchive(new CircusVcPacArchiveFormat());
        addArchive(new CriSpcArchiveFormat());

        // Batch 2 (18)
        addArchive(new BlackRainbowAdsArchiveFormat());
        addArchive(new BlackRainbowDatArchiveFormat());
        addArchive(new BlackRainbowGspArchiveFormat());
        addArchive(new BlackRainbowImpArchiveFormat());
        addArchive(new CyberworksAppArchiveFormat());
        addArchive(new CyberworksDatArchiveFormat());
        addArchive(new CyberworksDat2024ArchiveFormat());
        addArchive(new CyberworksOldDatArchiveFormat());
        addArchive(new CyberworksOldDat2ArchiveFormat());
        addArchive(new CyberworksDataArchiveFormat());
        addArchive(new CyberworksP8ArchiveFormat());
        addArchive(new DxLibMedArchiveFormat());
        addArchive(new EntisTeriosPacArchiveFormat());
        addArchive(new EushullyGpcArchiveFormat());
        addArchive(new EushullySndArchiveFormat());
        addArchive(new EushullySnrArchiveFormat());
        addArchive(new Fc01AgsiPakArchiveFormat());
        addArchive(new FrontWingDatArchiveFormat());

        // Batch 3 (2)
        addArchive(new KidDatRawArchiveFormat());
        addArchive(new KidP2tArchiveFormat());

        // Batch 4 (9)
        addArchive(new LeafAArchiveFormat());
        addArchive(new LilimAbmArchiveFormat());
        addArchive(new LilimFgaArchiveFormat());
        addArchive(new MagesLayArchiveFormat());
        addArchive(new MagesBinPairArchiveFormat());
        addArchive(new NScripterNs2ArchiveFormat());
        addArchive(new NitroPlusPakArchiveFormat());
        addArchive(new NitroPlusNpaSgArchiveFormat());
        addArchive(new MinatoDatArchiveFormat());

        // Batch 5 (10)
        addArchive(new UnityBinIdxArchiveFormat());
        addArchive(new UnityDsmArchiveFormat());
        addArchive(new UnitySpVmArchiveFormat());
        addArchive(new UnityPMasterDatArchiveFormat());
        addArchive(new XuseBinArchiveFormat());
        addArchive(new XuseGdArchiveFormat());
        addArchive(new XuseBgArchiveFormat());
        addArchive(new XuseHArchiveFormat());
        addArchive(new XuseWvbArchiveFormat());
        addArchive(new YatagarasuPkg2ArchiveFormat());
    }

    public static void RegisterImages(Action<IImageDecoder> addImage)
    {
        // Batch 1 (12)
        addImage(new EgnImageDecoder());
        addImage(new KtxImageDecoder());
        addImage(new SzddBitmapImageDecoder());
        addImage(new LzsBitmapImageDecoder());
        addImage(new MbObfuscatedBitmapImageDecoder());
        addImage(new SpritePicImageDecoder());
        addImage(new PnxXorPngImageDecoder());
        addImage(new PsmObfuscatedPngImageDecoder());
        addImage(new PtiCustomBitmapImageDecoder());
        addImage(new BishopGsaImageDecoder());
        addImage(new CriGxtImageDecoder());
        addImage(new CriXtxImageDecoder());

        // Batch 3 (15)
        addImage(new HuneXMzpImageDecoder());
        addImage(new IkuraTanImageDecoder());
        addImage(new IkuraGgsImageDecoder());
        addImage(new IkuraVrsDoImageDecoder());
        addImage(new IkuraYgpImageDecoder());
        addImage(new InterheartBmpRleImageDecoder());
        addImage(new InterheartEpfImageDecoder());
        addImage(new InterheartHmpImageDecoder());
        addImage(new InterheartKgImageDecoder());
        addImage(new IvoryMmdImageDecoder());
        addImage(new IvoryMoeImageDecoder());
        addImage(new KaguyaPl00ImageDecoder());
        addImage(new KaguyaPl10ImageDecoder());
        addImage(new KaguyaAps3ImageDecoder());
        addImage(new KaguyaApsImageDecoder());

        // Batch 4 (4)
        addImage(new LilimAbmImageDecoder());
        addImage(new LilimImgBmpImageDecoder());
        addImage(new LilimImgPngImageDecoder());
        addImage(new MagesBinImageDecoder());

        // Batch 5 (2)
        addImage(new RitsHbmImageDecoder());
        addImage(new UnityUtageImageDecoder());
    }

    public static void RegisterAudio(Action<IAudioDecoder>? addAudio)
    {
        addAudio?.Invoke(new AiffAudioDecoder());
        addAudio?.Invoke(new VocAudioDecoder());
    }
}
