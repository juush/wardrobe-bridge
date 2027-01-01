using System.Net;
using System.Net.Sockets;
using System.Text;
using WardrobeBridge.Radio;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The radio stream decoder: MP3 frame sync / consecutive frame reads, the PCM stream fed to
/// Dalamud's PlayLive, and the HTTP lease that keeps the response (and its content stream) alive
/// for the whole session. No Dalamud — NLayer only, the same package the plugin ships.
/// </summary>
public class RadioFramesTests
{
    /// <summary>The first four frames (4179 bytes — frame offsets 0, 1044, 2089, 3134) of a
    /// 440 Hz sine tone encoded by ffmpeg as MPEG-1 Layer III 320 kbps 44.1 kHz stereo. Same
    /// header shape as the live station (FF FB E0 64). Regenerate:
    /// ffmpeg -f lavfi -i "sine=frequency=440:duration=0.6" -c:a libmp3lame -b:a 320k
    ///        -ar 44100 -ac 2 -map_metadata -1 -write_xing 0 -id3v2_version 0 -f mp3 out.mp3
    /// then keep bytes [0, 4179).</summary>
    private static byte[] FixtureMp3()
    {
        const string b64 =
        "//vgZAAACORvRI13AAIAAA0goAABLeYvAhn+AAAAADSDAAAAHA1/Xs1xV005QEypB8x+Qw2Adg4QiQ4QdQ14PQzHGMxVGkx9" +
        "IUyDHkxtGExVEkw/DUwpCEwZA04INCjdA4QODjUgyCLQJgKDqBoSy5aAdFdQdib9w47DWGGMQa47kYsZ142/7/xuX56z7UjE" +
        "YpMN08spOZ591UpI3L7ffzr08bjEspMMMKSURiNxunp6enp5XTyykpLGFSkpKSX09PT09PT09PSUlJSUlJSUlJT09PT09PT0" +
        "9PSUlJSUlJSUlJT09PT09PT09PSUlJSUlJSUlJT09PT09PT09PSUlJSUlJSUlJT09PT09PT09ukpKSkpKSkpLFPT09PT5555" +
        "0lJSUlJSYYYW869PbzDwwAAAAADw8PDwwAAAAADw8PDzGey7Axyv3mMFACqjI/8TYwf4C6Mr3Sijf1DO8wicNyOrOG6gaCqn" +
        "nrCRAgBoTE6wxowu0MQMGLAOh4AbMCHAQFKzcWTPCV9W5v6TI61hTObaNtsxyX1pb9W0bRdxkJEmjESaKUMSrRuW3+47MUl4" +
        "zGYDMZyMMEMyQR5uxhYysfj20ZIKpg0XGNRoY3HxgIQmJhPVvSrKa7Vs3qusTEwvAIYMOh4w6IgQETCgVMKBmisz8/l9+Y7U" +
        "ppTZyCoKMGgwweEAsAzBQFMEAlBEYFARgMAVcJZT9jGHKXVF89vPGvdSNLIlmU5i8ReJaKKKgLKkxpNclle5UlWePalLl/36" +
        "1rGQZUyxnhUFZzBjOoekrkwm1GoftyWelVWteztVv3nV1ektNf5lWt3Ln09NjKaC1TVZE+t+46VXF0XijTKoZclYV4naVu//" +
        "/////PuMl1lKblizdrcsxb5RU//////yldJXu2O6y3yxYiVyfu2pUkxBTUU0LjCqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq//viZAAJ9ad/wZd9AAIAAA0g4AABGT4FAs/xBsgAADSAAAAE" +
        "dYADAVAJMwFoCRMFUBjTAPAVgwKkHcNbVr6zR9ip8xYYONMKqB6TBPwZQwW0FkMGNBMDAgQHJezzsRnaw5tG1q4HQb/Q+txU" +
        "XAeUcsPyxYoZMRTXKT2o88wapxT8pAqOzF2vVoi0t4qLtJTeZpBtpfUI9Tyj7jOZ81Z71mriJmk2qeEs+Lm1eKnqll75l33k" +
        "v9vX6tVhp35H1Y+GO11d9rP54xrSOl5atF6m6uH+NbpbkxrbFhaUwB8AlMB8AhjA8QQ8wcgIuMQjGtza/s3M2l0a7MQ2Caj/" +
        "OdOHy03xDje/PNNo0w4Bkw3IjcUFBeqin4INIBcYVIo2QMD4IALCij+T3GC4SPBArjxexHsmncShyLio0nMge40osVo9zzzj" +
        "4KUxkkYTNNVXdGs4omtyTLO92bLQllTL3cWNvjt0J02qWfLHDZPt2Gopmo6kQVGjaEzObdtFQzKxpRdvLyOpva7tNC+ZIPke" +
        "0Rj0hKMtuDIftubuHllOgcNjjlZPHC0xBTUU0LjCqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqTEFNRTQu" +
        "MKqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qv/74mQACPYSgUET/FmiAAANIAAAARZluQtPsG/IAAA0gAAABL1AAwH8COMCMAvTAwQSowUQJDMLtG+DTlNh40xEbQMKuB8z" +
        "VaCMkFk2Coje1FNSF8DEJS0E4t3w5r6bXxJJRt8uKDhkiPAjgwm9I3PFKdDaQxsx8vUvWdLmlaVTPS5xiKK0aramHQxs0vPX" +
        "bJ5Tnu2NidZsnmrQ6HRUpx17FUoh0viVohs8nGNrV9zp4o7G+4bUPi+Gnru+n7KtkMfUsrqH3nHPPNlmm+3TE0rfczUt5uGT" +
        "VZU53LW8XFpoXTEJtRvZyFdkaIAMAKABjAQwD8wIgCOMELBNTCdg8w0F91oM/6D0DCgwVswSIDmMCUAqDAgwJkwIAEMMBMAS" +
        "gcAFtca3DkbvX8zp7sn4K9j+ye2P0JkKbHbRw1/FObVVO5tnNgqgbdeuj9fatfpZZqVglqisDU3CVKhfSzKEEtO1Sl1b73Sf" +
        "93i3er5nSPdoZc2WGfoz7SnY+efOz6RFoXKXxydfciOfPewf1lTvqbxv850nabtKaKyJiCmopoXGFVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVUxBTUU0LjBVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVX/++JkAAn2IX9BM+wbcgAADSAAAAEayg0AT7DNwAAANIAA" +
        "AAQAL+AAYD4BHmBEgYBgXAJiYJuEoGFnDkJpae6SaSkN8mFHhARgTAEiYCmAnGBjATJgfoJwYFSAtAoBBTWD1V2T9pme67nm" +
        "dsvMdfWHhmqDGrECf1zp6VixHCnOk116fFepWCQLBuyJkkYwbBaXjNXCtmRvTINcS+rhDSZuwehpihdZ26WKS6cIqTqJJXpq" +
        "eRKxuTA0SYsXbCd3syoe2EhqWCq6hSdzZUcVg11jIiMHmWlDEDSsCsinsrL0SpI7B+8Hy6iHrQYByAOmBPARRglII+YRIEoG" +
        "J2jipwDGxab6uOQmJ/BThhJ4OiYJqCwmCGAohgg4RWYFKBWmAQAByQ4HBLJiy3Xt0FPupcHi9VrE637Z5AMbVcZfWVSlplOy" +
        "fRxmaGcOucduFQCLns2tpRiKsxsQVQdzbJRDSVvKbbvDcgeUxqHbKb4iMLxycJPykbZd56djHIPHzcWnwJKOTwhOQ5r+MRLJ" +
        "GSwBRgU9+d3Trw6jfEYfhF9a3tM+6LxmJG9kb1kpe0288sxq6BAIm4ctVW76W3nyaXRln2mIKaimhcYKqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqpMQU1F" +
        "NC4wqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqq";
        return Convert.FromBase64String(b64);
    }


    /// <summary>The same four frames with the first frame's 9-bit main_data_begin field
    /// (side info, bytes 4..5) set to 100: joining a live Icecast stream mid-song hands you a
    /// frame that expects 100 bytes of bit reservoir from earlier frames that were never
    /// delivered, so NLayer's first DecodeFrame returns 0 samples (BitReservoir.AddBits is
    /// false for a non-zero overlap on an empty reservoir).</summary>
    private static byte[] FixtureMp3MidStreamJoin()
    {
        const string b64 =
        "//vgZDIACORvRI13AAIAAA0goAABLeYvAhn+AAAAADSDAAAAHA1/Xs1xV005QEypB8x+Qw2Adg4QiQ4QdQ14PQzHGMxVGkx9" +
        "IUyDHkxtGExVEkw/DUwpCEwZA04INCjdA4QODjUgyCLQJgKDqBoSy5aAdFdQdib9w47DWGGMQa47kYsZ142/7/xuX56z7UjE" +
        "YpMN08spOZ591UpI3L7ffzr08bjEspMMMKSURiNxunp6enp5XTyykpLGFSkpKSX09PT09PT09PSUlJSUlJSUlJT09PT09PT0" +
        "9PSUlJSUlJSUlJT09PT09PT09PSUlJSUlJSUlJT09PT09PT09PSUlJSUlJSUlJT09PT09PT09ukpKSkpKSkpLFPT09PT5555" +
        "0lJSUlJSYYYW869PbzDwwAAAAADw8PDwwAAAAADw8PDzGey7Axyv3mMFACqjI/8TYwf4C6Mr3Sijf1DO8wicNyOrOG6gaCqn" +
        "nrCRAgBoTE6wxowu0MQMGLAOh4AbMCHAQFKzcWTPCV9W5v6TI61hTObaNtsxyX1pb9W0bRdxkJEmjESaKUMSrRuW3+47MUl4" +
        "zGYDMZyMMEMyQR5uxhYysfj20ZIKpg0XGNRoY3HxgIQmJhPVvSrKa7Vs3qusTEwvAIYMOh4w6IgQETCgVMKBmisz8/l9+Y7U" +
        "ppTZyCoKMGgwweEAsAzBQFMEAlBEYFARgMAVcJZT9jGHKXVF89vPGvdSNLIlmU5i8ReJaKKKgLKkxpNclle5UlWePalLl/36" +
        "1rGQZUyxnhUFZzBjOoekrkwm1GoftyWelVWteztVv3nV1ektNf5lWt3Ln09NjKaC1TVZE+t+46VXF0XijTKoZclYV4naVu//" +
        "/////PuMl1lKblizdrcsxb5RU//////yldJXu2O6y3yxYiVyfu2pUkxBTUU0LjCqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq//viZAAJ9ad/wZd9AAIAAA0g4AABGT4FAs/xBsgAADSAAAAE" +
        "dYADAVAJMwFoCRMFUBjTAPAVgwKkHcNbVr6zR9ip8xYYONMKqB6TBPwZQwW0FkMGNBMDAgQHJezzsRnaw5tG1q4HQb/Q+txU" +
        "XAeUcsPyxYoZMRTXKT2o88wapxT8pAqOzF2vVoi0t4qLtJTeZpBtpfUI9Tyj7jOZ81Z71mriJmk2qeEs+Lm1eKnqll75l33k" +
        "v9vX6tVhp35H1Y+GO11d9rP54xrSOl5atF6m6uH+NbpbkxrbFhaUwB8AlMB8AhjA8QQ8wcgIuMQjGtza/s3M2l0a7MQ2Caj/" +
        "OdOHy03xDje/PNNo0w4Bkw3IjcUFBeqin4INIBcYVIo2QMD4IALCij+T3GC4SPBArjxexHsmncShyLio0nMge40osVo9zzzj" +
        "4KUxkkYTNNVXdGs4omtyTLO92bLQllTL3cWNvjt0J02qWfLHDZPt2Gopmo6kQVGjaEzObdtFQzKxpRdvLyOpva7tNC+ZIPke" +
        "0Rj0hKMtuDIftubuHllOgcNjjlZPHC0xBTUU0LjCqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqTEFNRTQu" +
        "MKqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qv/74mQACPYSgUET/FmiAAANIAAAARZluQtPsG/IAAA0gAAABL1AAwH8COMCMAvTAwQSowUQJDMLtG+DTlNh40xEbQMKuB8z" +
        "VaCMkFk2Coje1FNSF8DEJS0E4t3w5r6bXxJJRt8uKDhkiPAjgwm9I3PFKdDaQxsx8vUvWdLmlaVTPS5xiKK0aramHQxs0vPX" +
        "bJ5Tnu2NidZsnmrQ6HRUpx17FUoh0viVohs8nGNrV9zp4o7G+4bUPi+Gnru+n7KtkMfUsrqH3nHPPNlmm+3TE0rfczUt5uGT" +
        "VZU53LW8XFpoXTEJtRvZyFdkaIAMAKABjAQwD8wIgCOMELBNTCdg8w0F91oM/6D0DCgwVswSIDmMCUAqDAgwJkwIAEMMBMAS" +
        "gcAFtca3DkbvX8zp7sn4K9j+ye2P0JkKbHbRw1/FObVVO5tnNgqgbdeuj9fatfpZZqVglqisDU3CVKhfSzKEEtO1Sl1b73Sf" +
        "93i3er5nSPdoZc2WGfoz7SnY+efOz6RFoXKXxydfciOfPewf1lTvqbxv850nabtKaKyJiCmopoXGFVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVUxBTUU0LjBVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVV" +
        "VVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVVX/++JkAAn2IX9BM+wbcgAADSAAAAEayg0AT7DNwAAANIAA" +
        "AAQAL+AAYD4BHmBEgYBgXAJiYJuEoGFnDkJpae6SaSkN8mFHhARgTAEiYCmAnGBjATJgfoJwYFSAtAoBBTWD1V2T9pme67nm" +
        "dsvMdfWHhmqDGrECf1zp6VixHCnOk116fFepWCQLBuyJkkYwbBaXjNXCtmRvTINcS+rhDSZuwehpihdZ26WKS6cIqTqJJXpq" +
        "eRKxuTA0SYsXbCd3syoe2EhqWCq6hSdzZUcVg11jIiMHmWlDEDSsCsinsrL0SpI7B+8Hy6iHrQYByAOmBPARRglII+YRIEoG" +
        "J2jipwDGxab6uOQmJ/BThhJ4OiYJqCwmCGAohgg4RWYFKBWmAQAByQ4HBLJiy3Xt0FPupcHi9VrE637Z5AMbVcZfWVSlplOy" +
        "fRxmaGcOucduFQCLns2tpRiKsxsQVQdzbJRDSVvKbbvDcgeUxqHbKb4iMLxycJPykbZd56djHIPHzcWnwJKOTwhOQ5r+MRLJ" +
        "GSwBRgU9+d3Trw6jfEYfhF9a3tM+6LxmJG9kb1kpe0288sxq6BAIm4ctVW76W3nyaXRln2mIKaimhcYKqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqpMQU1F" +
        "NC4wqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqq" +
        "qqqq";
        return Convert.FromBase64String(b64);
    }

    private static readonly int[] FixtureFrameOffsets = { 0, 1044, 2089, 3134 };
    private const int FixtureFrameCount = 4;
    private const int FixtureFirstFrameLength = 1044;

    // ---- MpegFrameReader: consecutive frames ---------------------------------------------

    [Fact]
    public void Reads_four_consecutive_frames_without_shifting_the_payload()
    {
        var raw = FixtureMp3();
        using var reader = new MpegFrameReader(new MemoryStream(raw));
        for (var i = 0; i < FixtureFrameCount; i++)
        {
            var frame = reader.NextFrame();
            Assert.NotNull(frame);
            var start = FixtureFrameOffsets[i];
            // The full frame payload matches the bytes at this frame's offset. Before the window
            // reset, frame 1 started with the previous header glued to the next frame's bytes
            // (FF FB E0 64 FF FB E2 44 instead of FF FB E2 44 …).
            Assert.Equal(raw.AsSpan(start, 4).ToArray(), frame!.RawData.AsSpan(0, 4).ToArray());
            Assert.Equal(raw.AsSpan(start, frame.FrameLength).ToArray(), frame.RawData);
            Assert.Equal(0xFF, frame.RawData[0]);
            Assert.Equal(0xFB, frame.RawData[1]);
        }
        Assert.Equal(FixtureFrameCount, reader.FramesDecoded);
        Assert.Null(reader.NextFrame()); // end of stream after the last frame
    }

    [Fact]
    public void Skips_leading_garbage_until_the_first_frame_header()
    {
        var raw = FixtureMp3();
        var garbage = new byte[27]; // constant 0x11s: no 0xFF, no false sync
        Array.Fill(garbage, (byte)0x11);
        var stream = new MemoryStream();
        stream.Write(garbage);
        stream.Write(raw);
        stream.Position = 0;

        using var reader = new MpegFrameReader(stream);
        var frame = reader.NextFrame();
        Assert.NotNull(frame);
        Assert.Equal(raw.AsSpan(0, 4).ToArray(), frame!.RawData.AsSpan(0, 4).ToArray());
    }

    [Fact]
    public void Logs_first_frame_sync_once_with_the_skipped_byte_count()
    {
        var raw = FixtureMp3();
        var stream = new MemoryStream();
        stream.Write(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 }); // 5 skipped bytes
        stream.Write(raw);
        stream.Position = 0;
        var lines = new List<string>();
        using var reader = new MpegFrameReader(stream, lines.Add);

        Assert.NotNull(reader.NextFrame());
        Assert.NotNull(reader.NextFrame());
        var line = Assert.Single(lines);
        Assert.Contains("[radio] first frame synced after 5 skipped bytes", line);
        Assert.Contains($"frame len {FixtureFirstFrameLength}", line);
    }

    // ---- Mp3PcmStream: decode to PCM ----------------------------------------------------

    [Fact]
    public void Mp3PcmStream_decodes_the_fixture_to_float_pcm()
    {
        var raw = FixtureMp3();
        using var pcm = new Mp3PcmStream(new MemoryStream(raw));
        var buf = new byte[16384];
        var total = 0;
        int n;
        while ((n = pcm.Read(buf, 0, buf.Length)) > 0) total += n;
        // MPEG-1 Layer III 44.1 kHz stereo: 1152 samples * 2 channels * 4 bytes (float32) per
        // frame. The first frame (mid-stream join, empty bit reservoir) decodes to 0 samples,
        // so at least 3 frames' worth must come out.
        Assert.True(total >= 3 * 1152 * 2 * 4, $"expected >= 3 frames of float stereo PCM, got {total} bytes");
        Assert.Equal(0, total % 8); // whole stereo float sample pairs
    }

    [Fact]
    public void Mp3PcmStream_does_not_treat_an_empty_reservoir_first_frame_as_end_of_stream()
    {
        // Joining a live stream mid-song: the first frame has no full bit reservoir, so NLayer
        // decodes it to 0 samples. FillPcm used to return false on that, which PlayLive read as
        // EOF — playback ended and the service looped reconnects with no audio. The stream must
        // keep pulling frames until one yields PCM.
        using var pcm = new Mp3PcmStream(new MemoryStream(FixtureMp3MidStreamJoin()));
        var buf = new byte[16384];
        var n = pcm.Read(buf, 0, buf.Length);
        Assert.Equal(9216, n); // one decoded frame of float stereo PCM, not 0
    }

    // ---- RadioStreamLease: response lifetime --------------------------------------------

    [Fact]
    public async Task Lease_keeps_a_chunked_stream_readable_until_disposed()
    {
        await using var server = new ChunkedServer();
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var lease = await RadioStreamLease.OpenAsync(http, server.Url, CancellationToken.None);
        async Task<int> ReadSomeAsync(int limit)
        {
            var buf = new byte[16384];
            var total = 0;
            while (total < limit)
            {
                var n = await lease.Stream.ReadAsync(buf);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        // The chunked body streams in 1044-byte chunks; read past 20000 bytes, well after the
        // headers arrived — the response stays alive while reading.
        Assert.True(await ReadSomeAsync(20000) >= 20000);
        Assert.True(lease.Stream.CanRead);
        lease.Dispose();
        Assert.False(lease.Stream.CanRead, "disposing the lease must dispose the body stream");
        http.Dispose();
    }

    [Fact]
    public void Disposing_the_pcm_stream_disposes_its_lease()
    {
        var lease = new RecordingLease(new MemoryStream(FixtureMp3()));
        using (var pcm = new Mp3PcmStream(lease.Stream, lease))
        {
            var buf = new byte[16384];
            Assert.True(pcm.Read(buf, 0, buf.Length) > 0);
        }
        Assert.True(lease.Disposed);
    }

#if NET10_0
    [Fact]
    public async Task Disposing_the_response_early_breaks_the_still_streaming_body_on_net10()
    {
        // The original radio bug, proven at the layer that caused it: a chunked stream whose
        // HttpResponseMessage is disposed while its body is still being read starts a background
        // drain read on the socket, and the next read throws NotSupportedException ("This method
        // may not be called when another read operation is pending."). RadioStreamLease exists to
        // keep the two lifetimes tied; if the lease ever regresses, this fails (net10 only — the
        // .NET 8 runtime does not drain on dispose).
        await using var server = new ChunkedServer();
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var resp = await http.GetAsync(server.Url, HttpCompletionOption.ResponseHeadersRead);
        var body = await resp.Content.ReadAsStreamAsync();
        Assert.True(await ReadAtLeast(body, 1000) >= 1000);
        resp.Dispose(); // the bug: using var resp = await SendAsync(ResponseHeadersRead)

        // The disposed response's background drain read races the body reader on the same
        // socket: the next read throws NotSupportedException (another read is pending) or, if
        // the drain already tore the connection down, HttpIOException. Either way the body is
        // no longer a clean stream — which is the whole reason RadioStreamLease exists.
        var ex = await Record.ExceptionAsync(async () =>
        {
            var buf = new byte[16384];
            for (var i = 0; i < 64; i++)
            {
                var n = await body.ReadAsync(buf);
                if (n <= 0) break;
                await Task.Delay(2);
            }
        });
        Assert.NotNull(ex);
        Assert.True(ex is NotSupportedException or HttpIOException,
            $"expected NotSupportedException or HttpIOException, got {ex.GetType().FullName}: {ex.Message}");
        http.Dispose();
    }

    private static async Task<int> ReadAtLeast(Stream s, int want)
    {
        var buf = new byte[4096];
        var total = 0;
        while (total < want)
        {
            var n = await s.ReadAsync(buf);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
#endif

    // ---- test helpers -------------------------------------------------------------------

    /// <summary>Records Dispose calls to prove ownership hand-off from Mp3PcmStream to its
    /// lease without going through HTTP.</summary>
    private sealed class RecordingLease : IDisposable
    {
        private readonly MemoryStream _body;
        public bool Disposed { get; private set; }
        public RecordingLease(MemoryStream body) => _body = body;
        public Stream Stream => _body;
        public void Dispose()
        {
            Disposed = true;
            _body.Dispose();
        }
    }

    /// <summary>Minimal chunked-encoding HTTP/1.1 server on a loopback port. It answers every
    /// GET with "200 OK", "Transfer-Encoding: chunked", "Content-Type: audio/mpeg" and streams the
    /// fixture in small chunks (no Content-Length) — the Icecast shape that makes .NET start a
    /// drain read when the response is disposed while the body is still open.</summary>
    private sealed class ChunkedServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public string Url { get; }

        public ChunkedServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"http://127.0.0.1:{port}/stream";
            _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct); }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { return; }
                _ = Task.Run(() => ServeAsync(client, ct));
            }
        }

        private static async Task ServeAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    var net = client.GetStream();
                    // Read the request head (enough for a GET).
                    var buf = new byte[4096];
                    var seen = 0;
                    while (seen < buf.Length)
                    {
                        var n = await net.ReadAsync(buf.AsMemory(seen), ct);
                        if (n <= 0) break;
                        seen += n;
                        if (seen >= 4 && buf.AsSpan(0, seen).IndexOf("\r\n\r\n"u8) >= 0) break;
                    }
                    var head = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: audio/mpeg\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
                    await net.WriteAsync(head, ct);

                    // Stream the fixture looped, in 1044-byte chunks (one MP3 frame each, like an
                    // Icecast mount that never ends), so a lease test has more than one read's
                    // worth of body to pull across chunk boundaries.
                    var body = FixtureMp3();
                    var chunk = new byte[FixtureFirstFrameLength];
                    var sent = 0;
                    while (sent < 128 * 1024 && !ct.IsCancellationRequested)
                    {
                        for (var i = 0; i < chunk.Length; i++)
                            chunk[i] = body[(sent + i) % body.Length];
                        var size = Encoding.ASCII.GetBytes(chunk.Length.ToString("x") + "\r\n");
                        await net.WriteAsync(size, ct);
                        await net.WriteAsync(chunk, ct);
                        await net.WriteAsync("\r\n"u8.ToArray(), ct);
                        await net.FlushAsync(ct);
                        sent += chunk.Length;
                        await Task.Delay(2, ct); // trickle across read calls, like a live stream
                    }
                }
                catch (Exception) { /* client disconnected: expected in the dispose-early test */ }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }
}
