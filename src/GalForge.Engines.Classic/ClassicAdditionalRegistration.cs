namespace GalForge.Engines.Classic;

internal static class ClassicAdditionalRegistration
{
    internal static void Magic(Action<IArchiveFormat> add)
    {
        add(new MusicaFrames(true));
        add(new FrontierPcArc());
        add(new FrameSequenceArchive(true));
        add(new FrameSequenceArchive(false));
        add(new VnSystemVfsArchive());
        add(new AoiVfsArchive());
        add(new DigitalWorksPackage(false));
        add(new DigitalWorksPackage(true));
        add(new ExternalIndexArchive("DigitalWorks", "PAC", ".hed"));
        add(new ExternalIndexArchive("PSP", "QPK", ".qpi"));
        add(new ExternalIndexArchive("SLG", "SPD", ".spl"));
        add(new ScoopGxArchive());
        add(new TanakaVpkArchive());
        add(new TanakaMbfArchive());
        add(new EdoireArcArchiveFormat());
        add(new KitsunemimiPakArchiveFormat());
        add(new TechnoBrainIpqArchiveFormat());
        add(new CarriereArcArchiveFormat());
        add(new CarriereScenarioArcArchiveFormat());
        add(new CherryPak2ArchiveFormat());
        add(new CherryDatMykArchiveFormat());
        add(new ClickTeamMfArchiveFormat());
        add(new HspDpmArchiveFormat());
        add(new KScriptKpcArchiveFormat());
        add(new StudioEgoPak0ArchiveFormat());
        add(new FosterC24ArchiveFormat());
        add(new FosterC25ArchiveFormat());
        add(new FosterFa2ArchiveFormat());
        add(new HcSystemPakArchiveFormat());
        add(new OneUpArcArchiveFormat());
        add(new WintersNamesArchive(false));
        add(new WintersNamesArchive(true));
        add(new WintersFramesArchive(false));
        add(new SeparateNamesArchive(false));
        add(new SeparateNamesArchive(true));
        add(new VariableNamesArchive(false));
        add(new VariableNamesArchive(true));
        add(new ElfVsdArchive());
        add(new SequentialArchive("Seraphim", "MC", ".mc"));
        ClassicTableFormat.Register(add);
        add(new AdvDxPkdArchiveFormat());
    }

    internal static void Structural(Action<IArchiveFormat> add)
    {
        add(new MusicaFrames(false));
        add(new TanakaBmxArchive());
        add(new AbelBinArchive());
        add(new AdvSys3Archive());
        add(new MyAdvPacArchive());
        add(new ScoopApgArchive());
        add(new ParsleyScenarioArchive());
        add(new IndexedOffsetArchive(false));
        add(new IndexedOffsetArchive(true));
        add(new NejiiCdtArchiveFormat());
        add(new NejiiPcdArchiveFormat());
        add(new StudioEgoDatArchiveFormat());
        add(new StudioEgoOldDatArchiveFormat());
        add(new SysDDpkArchiveFormat());
        add(new WintersFramesArchive(true));
        add(new ElfVolArchive());
        add(new TriangleDatArchive());
        add(new SequentialArchive("Triangle", "SUD", ".sud"));
        add(new SequentialArchive("Triangle", "IAF", ".iaf"));
        add(new SequentialArchive("Irrlicht", "PACK", ".pack"));
        ClassicTableFormat.RegisterStructural(add);
        add(new CherryPakArchiveFormat());
        add(new StrikesPckArchiveFormat());
    }

    internal static void Images(Action<IImageDecoder> add)
    {
        add(new ArtdinkImage("AGI"));
        add(new ArtdinkImage("FAC"));
        add(new ArtdinkImage("TAG"));
        add(new ArtdinkImage("TEX"));
        add(new ArtdinkImage("TXF"));
        add(new PspGimImage());
        add(new DigitalWorksTxImage());
        add(new HypatiaLpgImage());
        add(new RisaSygImageDecoder());
        add(new TechnoBrainIpfImageDecoder());
        add(new TechnoBrainIphImageDecoder());
        add(new CarriereCgdImageDecoder());
        add(new FosterC24ImageDecoder());
        add(new FosterC25ImageDecoder());
        add(new HcSystemOpfImageDecoder());
        add(new StrikesLagImageDecoder());
        add(new StudioEgoAntImageDecoder());
        add(new SysDDbmImageDecoder());
        add(new PackedBitmapImage(false));
        add(new PackedBitmapImage(true));
        ClassicRasterImage.Register(add);
        add(new ElfRaster("G24", ".g16", ".g24", ".g32"));
        add(new ElfRaster("GP8", ".gp8"));
        add(new ElfRaster("MSK16", ".msk"));
        add(new ElfRaster("MSK", ".msk"));
        add(new VnEngineZawImage());
        add(new KScriptKgpImageDecoder());
        add(new KScriptKslImageDecoder());
        add(new CherryGrp3ImageDecoder());
        add(new CherryGrpEncImageDecoder());
        add(new CherryGrpImageDecoder());
        add(new BeFAloImageDecoder());
    }

    internal static void Audio(Action<IAudioDecoder> add)
    {
        add(new ClassicWrappedAudio("Ipac", "WST", ".wst"));
        add(new ClassicWrappedAudio("Kaas", "KAAS", ".kaas", ""));
        add(new WildBugWpnAudio());
        add(new SysDDwvAudioDecoder());
        add(new TechnoBrainWapeAudioDecoder());
        add(new ClassicWrappedAudio("Sviu", "KOG", ".kog"));
        add(new ClassicWrappedAudio("MicroVision", "IKM", ".ikm"));
        add(new ClassicWrappedAudio("Aoi", "AOG", ".aog"));
        add(new ClassicWrappedAudio("Ankh", "PCM", ".pcm", ""));
        add(new ClassicWrappedAudio("TmrHiro", "TMR", ".tmr", ""));
        add(new ClassicWrappedAudio("TamaSoft", "ESD", ".esd"));
        add(new ClassicWrappedAudio("BellDa", "PW", ".pw"));
        add(new BeFVzyAudioDecoder());
    }
}
