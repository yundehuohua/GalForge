// Format references (MIT): GARbro-Mod ArcFormats/ScrPlayer/*Table* (morkt).
using System.IO.Compression;

namespace GalForge.Engines.Classic;

internal static class ScrPlayerTables
{
    private static byte[] Inflate(string b64, int len)
    {
        using var z = new ZLibStream(new MemoryStream(Convert.FromBase64String(b64), false), CompressionMode.Decompress);
        byte[] o = new byte[len];
        z.ReadExactly(o);
        return o;
    }

    private static readonly Lazy<byte[]> s_IColorBitsTable1 = new(() => Inflate("eNrlk8UOg0AARJeub93d3d39/3+qbbothdDAgT0QzpPJy+RlxAYhEoaATRBGEGokhAVmEKAAiZMY1DBBCN8hwPSdsx4t0Owrx0HMoUaTz34EApqRefXTp0Vxtui3SIJEf/opyR855Hf4gub0PqtIflrmgy+/RPMW/YaRLw6SP3bI79rsr+n7+dSi3/yzf+iQ3+ZLw/6yaX/fZn/dtH+n0P9Nif+5q/6PCv3PlPhfuep/rdD/xQP/3/v8/1uF/q8e+P/J3/9/ADoGQ1k=", 2048));
    internal static byte[] IColorBitsTable1 => s_IColorBitsTable1.Value;

    private static readonly Lazy<byte[]> s_IColorBitsTable2 = new(() => Inflate("eNrtk4VulFEQRmsj3yIFCqUUa3F3d9ri7u7u7m7F3d3d3d+N4e7N8vcuDSEkpAk8wOTk5MzHrP20i7TiclxNGlIGK6VgDtfgCpSmBbjAgo3aS4dgImdjGfYxKFUaEEktSpfGnBt7w1nak6tzeWnBlSgDYylF++Co1KE0roITGMlVpS7nYKq05Mq4wTFK5UwirkjpWIsnzNJMu2KH4zeK86VenC9NcMb4myRPB2kHztYi3PnOx0IiTLf7lZyrrY3f3fGbO/54u6+Pg1Lb8R9oW+Pnc47U1AHGvxLlS1N8YMZq7Rz4z4/zsQTnjL8Fs3Wwtjd+X+xJ8n9h/B4R/9Hm3xuHvf89DI/7a0fnfy3K1/545Py76dBS/E8Zf5vkYRcmG78Qt5z/YiLtZP7rzb8NZ2HmD//YF+e/3/s/03YJ/4HGvxT4v+Of9Z+X6H/e+Ftd/ynWfyn2Jvm/CvqPcf2PeP/jGOH7T3P+10v0X4PHvv/uUvxPG397pP9t57/I+s+w+xXJ/WOfnP8B738/6H858H9v/Tck9V/g+6/CWeNvxtxE/7uhP4YF/Ue5/oe8/0OMK9H/atD/4y/6nzT+Tut/DJNc/5vOf7nvv873nxX5/wnOv9j7Pw36Xwz83/Kf7v/1P77/52Vs/5//8v5flrH9f/2//9/Z/zd3ndQ6", 2048));
    internal static byte[] IColorBitsTable2 => s_IColorBitsTable2.Value;

    private static readonly Lazy<byte[]> s_IControlTable1 = new(() => Inflate("eNrtWfWT01AYhCuXp8Xd3d39gMPd3d3d7XB3d3d3+PMg33vNNCGk7TWEC9/7qbPTJjvf7Oxsd1bepZ8SPwrKWfPoucTBX5/HWT3Ab+gGwE+tEzZmXUg7wGvJMxvTaYWHAB+gE+F7SsrbmHa1dgNua70GfJhuAfyRzIXf76FV4f3T1fNkBj2v+Ml+xU8KFT9pns5PEuSL4uctgf+sw98NcB+2xMbslOKnNTR/CW0GuD3dqvlJOn/yFq+u79+m+Pkrxc96p/PTXe772aQUPzsC+Im+/4K+/5jiF99ZRXj+bep+Vttz/+fc7qcWvL+Dc/8EeP9Ivh74T+r7CxQ/a0obAq4g6mr+Fq77x/2m/3g//cXlDPpv9uh/362/6BuW/qzSH/Svb2PJc9Ofz2Hv3PqzJlr/50H685opfrEA7p3v0X+v1v8K2+nWn88MQ3+e9OrPpJ/+srGj/xmtP3PpPzlu/pf9QvX/UL7U4/+NYfqfr4vM/52D/c+v+vp/R3b+5w3y8z/fFI3/+dTc9BfVSud/0TPFL28E+Z+/8Ppf7AvF//ey87+Y7eg/ys//sgh5/g/4y/n/qKzkv6zi6//W2flf3swz/8dElP+Dos5/WSfI//LOv81/0crJ/8q++X8pbv4XR8P0v6iFPP9HIM//XqXM/8fO//8HOeb/4kjzf3SG/F+GPP/fI+//g/+z/r/c9H9X/7+Wof8PiV3/XxOm/2V35Pk/zPT/PPv/6jj3/+QH5Pm/Ak3/7+/r/4FZ9v9VMen/2yPv/9cD+//CMt7/L5r+jzr/25j+j7r/Y9//VyLv/2PN/o96/5+FfP8vRp7/i0z/N/s/4vzvhHz/P232f9T7f0fT/1Hn/1fT/83+jzj/pyDv/9/M/o96/29k9n/U+d/D9H/U+/9L5Pl/G/n+/9Ds/6j3f2H6P+r8H276P+b+/xNZ+uen", 16384));
    internal static byte[] IControlTable1 => s_IControlTable1.Value;

    private static readonly Lazy<byte[]> s_IControlTable2 = new(() => Inflate("eNrtmedz00AQxUGxTnd7dyT0DqL33jskQEiA0HvvvffeQ++9/LFxLGecSKfmw/hs9qPHs3p+s1r/5s3j28lQy60ZYfd0JlpuZrg9IDMy93mY081ynT7ivN2//TMDe3Tu+1He92QQnWG5bAkZQ8Z683R613nS3XJJL77LmycDu87zPWRc9vmTnfEd+uKWT/9P9vmL2WxvXlz36zuTLBe2FvRZrUrfmaDWp9Pa9Wk/2jvaP5vjzdOpfn22KPv7lnbSX6jSZ3ND9Hv4/YMd9E9n0il5/TqVf8oL+vxIGv98X87/LFgR7R+W5/c/T7V/2By3f2hW67P5fv/8UNA/bIKV3jwwlX9GO/k/XIr9Q33Y/qEmq7+6oA99le//jqT7F3f19g8b0/hnC7z9y6cx/ofo3T80hrx/+/3+5ceo+4c1Kv/yVxXd/1rN/a9P4x+a8ve/LNo/3xl5/5m4/YvLSe8fRNA/PwUN3jzfHXf/sK4k92+F7Z8f893/BuX7vyrx/ls0//+PFnP/fEvM/rfp3b+4pNYXTuD//0Ak/28j/6P3Lx6l4v9e4/gvNfl/3ET+iytJ9y8/lYP/4lyZ+D84sP+D6fnPTyL/S8t/cVWT/xe1+H+ig//ijmn8l9/N4r/8UhT/4/L/mX+W/+9F8v8C8h/zf1Xn/wdl4f81U/K/uJ+e/+IZ8t/w/H8W8/9/nf+JWl++SJf/5Wvkf0z+f4j53zz+y7eJ8/+HsvD/NOZ/5H+4f9mqyf8bfyn/3zSN/+KJYfn/R0nyP/b/mP8x/1dv///YmP7/XRH9/2/kP/b/mP+x/0f+Y/9f4f3/Z+z/Mf9j/18x/f9Pw/L/V+z/Mf9j/sf+H/t/5D/2/5j/je7/36Ts/18i/7H/r8D+/1Xi/P8e+3/M/8b1/8+x/6+Q/v9bMfffBqEU5GA=", 16384));
    internal static byte[] IControlTable2 => s_IControlTable2.Value;

    private static readonly Lazy<byte[]> s_IControlTable32 = new(() => Inflate("eNpjZWZkYGFiZGBjZ2RgZgSyuRkZWFmBfA4In40HIs/KgiTPBhTnhfBZofo5BNH0c0L47HzY9XMIoeqn1H52fhz2c2HXzy5AXfs5RUj0v/Dw8v+Ij3/RoRn/ADUoC5w=", 1024));
    internal static byte[] IControlTable32 => s_IControlTable32.Value;

    private static readonly Lazy<byte[]> s_ImgControlTable1 = new(() => Inflate("eNrtWfOTI2EUzN0kmU9ztm3btm3b2rP3bNu2bdu27fsXbpTMzG6S3eCyyeb9mHr18r6uTqerq0kaS1vLKPMzLpxvxo/jTJapfCL+hXk8F26eYNnMmax90Gjrc3l+3TqSM6E4/C48SZmz85yJZrPvl6Qd5H2OLdD2cSEUhvvL89koKWfim+Pk1mnKnG8j7l+07WNMBGkfzSEb9PdxZuU+Givfn47r4+HKHNUQv/+ebR/dRe3k/cH8RG2f34lToxHSnFbgt4j3FuHEtvukhfh9Q6LEP1ePn7wV8edW708R9y0afnxAwY+y6PAzzOPXKv55En70So+f9bLjf4w2SftkDDpkuB9XxV9Yuo93Iyt+qt43i/df2vbJLNxaxp8uAv74+Ia8v1bCj5uSW7b7OI/4ubP7/JNW6v5fziRU1/CTHQp+UlyHPwUKI00M/Gc08F/btk8v4CQq/+3192kRI/9sPk6m8U9yRcl/JoV/3FfGPwi/sd1n+Tzgf4/I/34n/G+NzD9dTrLiEs75p8fs/OdV+MfIJf8zRP4bOuIfx8MNHPJ/kHbV+Ke1KLHz/0TEM9Bz/dOr4u/3nI7/tCr/16Kvf7ZMp/+bKv/9/ov+U0r4ST1N/0JlD/hf41v9k4IR9c/Keaj/99HU/xVv9U9XafonD3T//x9V/gcY9U8TONc/uW9/fzG7/kvp75PJEfR/RK9/1shz/ZN3HvDfxU399yTHXeq//P/XP9mo8U+2kQIG/Xvh//SO+P6aGn5GVf+v44b/D/Wb/3+W8LOZgeX/9Ghw+z/t5KX/Z7f7fzfH/s86GvmnGXzl/7S0H/x/nWv/Zwn94P+rdf6fiuXwlf8LZcX37/PO/+lCf/k/+xHR/9m3QPR/+inQ/V/47dj/WVXH/i/s9aX/0yV6/dMPge3/Qs4o/H9x8Po/O+Ek/6eH/B9d/Qsng9v/WRm/5/+6Psv/6yH/e53/t3vn/8KKGMz/KwMy/3+H/O8y/9825P+WkP8DJf8LD1X//xq4+V/4Bfk/yPL/pVid/5f6Pf8X9ZX/s4ri+3sHS/4XzkTK/5Ug/3uif3baSf5/5Nj/2bDQzf/sSyzO/9D/Q/9/GPp/6P+DtP+vAv0/9P+Q/6H/h/wP/T/0/273/5eh/w/J/v+Pm/1/4xDu/09B/w/530X//xP6f+j/Q7j/7xGD+b879P/Q/0P+91n/nz8I+v9qkP+h/4f+PwT7/7PQ/0P/D/2/0f//AVWfxMc=", 16384));
    internal static byte[] ImgControlTable1 => s_ImgControlTable1.Value;

    private static readonly Lazy<byte[]> s_ImgControlTable2 = new(() => Inflate("eNrtl3dTGzEQxX22dlfS2XScAKEmQCihB0IN6b333r//V4gOKTG54HiIySyx9o8b+6x7fn5a/+aNsKIK8A1S7FAJaFXENrDYqUqA2Is95hIot040qWdUoudVEQAMdqkSDdAEjUKZTno99Xk99YOloUxP4zSGJ4J+FtudfiXou53+FFbpNJTxz/6Pvd5cpEGV0HDN31ylKRqBsp72ej3n9eYKWLOx53/G3PzpfzbzN9dr/mYbq+ZWI399+0d+s+5+/0Jz+c3WYfPrNa/Xq/n8etHnN+dD/iWv1+fApp98fr2cy7+zL/8dl/9ew/1/yDz/B2H+9/P57Zs687/g5n85zH83l/9azd8+cfkfHWL+m0cw/xtHP//07e/zt88Pnr99tW/+d7FqPzbcf+H/P+Tfvmh9/tMvTfL/ukX4/3DA/J/W4f9Zjv+Xwn9L9v9n6f9o+v+99L/wH2H/f5X+3+P/XXP9r4pJQZWSQilxryopALiL/D0Y91l+Hd2lw7p1lwrvwT+XPZ/dY+qfQxvW8df1zCP7/np60+n1pu3v9E37d3t9ZYzHX1e8Xpd5/G017H8H0/53eX06y+TfE/K3xzl/0xv+/yNM/seF/5VI+R89HvxXloV/Tv7Ttcj535b+Z+V/U/hn7f+ByPmfkf5n5X9S+Gflfzdy/vul/+X8HzH/g5HzvyD9z9r/88K/nP8Z+V+V/mflf134Z+3/ucj5n5L+Z+V/XPhn5X8ncv6HpP/l/B8x/8OR878k/c/a/4vCv5z/Gfnfkv5n5X9D+Gft/77I+Z+W/mflf0L4/5f+3wG/kVnU", 16384));
    internal static byte[] ImgControlTable2 => s_ImgControlTable2.Value;

    private static readonly Lazy<byte[]> s_ImgControlTable32 = new(() => Inflate("eNrt10lPwlAYheEWaO1gQQUURGYcQBFkUEGZ/v+f4ia3GxewwMUhOWfREGi+3FB48ubzcq6TdV3H81wnlzVXxr73Y/NZYF6j9L7/9753Ya7QXAfmw2s7H+ZPm//3+UU7n3Qw5weJnQ8uMedHt+nzvwI9/xs7H7+Bzi+l37/A+fuH5fT/3wKdfy7+Z6T+2+fhP5nKP9J//EXuf6X+Q/3/yD+0/zVy/6/qP9T/s/xD/W/J/d+r/9r/if3Xyf2P1X9o/0fyr/0f6P9T/Yf6X8g/tP/v5P776j/U/6P8Q/2vyf031H/t/8T+m+T+J+o/tP8f8q/9H+j/V/2H+l/KP7T/VXL/A/Uf6v9J/qH+N+T+K+q/9n9i/w/k/ofqP7T/L/Kv/R/of67+Q/1/yz+0/3fk/rvqP9R/T/6h/nfH5/eJTa8F", 16384));
    internal static byte[] ImgControlTable32 => s_ImgControlTable32.Value;

    private static readonly Lazy<byte[]> s_ImgDeltaTable2 = new(() => Inflate("eNrtmQWT2zAUhEuSZUFTSLlXZmZmZmZmZmZmZmZmZmaGv1TZmfTsXny1YydxkvcDNDvPO5udL4tyIBXlwiVQTqUayoNLk5qIIITL4AK4KFJIOxygo3BQ7YoL4iJKJSTYIkSVCoih3Ep1hBFHofcl5fsa8n0pnF97T5qr7XExpCh1cF5ciDTBGaQBLqxURgLnk+8rau9xccN7Tb+qrl/LqM+W4oDaAwf5aU2fNEZCbSvfl9fes3VmfbVPpj5brJTT9ElrXb8ZzlDKSv0qIX3SMKK+fr/ayaiv9pb6vXCQtAnfT+rZuZ8OJfUz76cD5f2NbN5f2/T9W+IAWyH1W+n3N5X6dcP3q4PM+qSF4ft3CN3Pz+n6w8z3q52t78/qPz8m/R8Qvp/2t+c/HeyF/3Si/P7dpH6/sP9s/N/7e5r12ZZMfbV71P53MeqLuzggHjv3Xx1i9F/t6MZ/OiWy//za//2nY3X/R5jvZzOd+M+mG/NP+8Yz/3RaKP90dIT8b7POPx2Z2PyzNUb/2RJX+Z8aff7pHE1fPHOTfzrOmH82z57//JAn/s/6N/98pWX+V3mffzZf3j8hsflnsyP7T4fb8H+ynv8x5vvpJEf+m/pfXIhn/vnhUP7Zwqz557es8y+up07/833R51889KD/T/mq/xdY5V+8iUH/P5X9/8mf/c92RNv//IQj/8/4tP/n+rf/+Q2j/+KdG//Febf9zzd62P8z7Pkvjsam/9kyy/7fFIP8X/ZB/2/wU/8nhv/FS+D/qPh/twf9vz2N+f+z/P394FP+vwL8D/xvq/+3JoD/l8eI//cA/yeU/+/Elf93WvO/eJ4N/79NIf5f76L/L3nQ/6uThP/fe59//kDevznl+P+AE//FReB/x/x/0Og/X+sq/0dc//9/M/78z3elAv/zk8D/sP/D/p+2/P9L9t832P+B/5N6/38C+z/wv0f8fzwp9v+vsP/r+/+PNNr/z8ag/x/J/n8B+z/wv6v9/7ar/f93Uu7/91Ji//8J/O+L/f8V8D/s/wng/4/y9/c+7P/A/7D/w/4P/C/5f79v9v8v2fD/a9j/027//w77f0z2/73A/0m+/1+F/R/2/8j9/wchThiH", 16384));
    internal static byte[] ImgDeltaTable2 => s_ImgDeltaTable2.Value;

}
