using OpenUtau.Api;
using Xunit;

namespace OpenUtau.Core.G2p {
    public class G2pTest {
        readonly ITestOutputHelper output;

        public G2pTest(ITestOutputHelper output) {
            this.output = output;
        }

        [Fact]
        public void ArpabetG2pTest() {
            var g2p = new ArpabetG2p();
            Assert.Null(g2p.Query(""));
            Assert.Null(g2p.Query(","));
            Assert.Null(g2p.Query("-"));
            Assert.Equal("v ow k ah l", string.Join(' ', g2p.Query("vocal")));
            Assert.Equal("v ow k ah l", string.Join(' ', g2p.Query("%v,oca l")));
            Assert.Equal("v uw ow", string.Join(' ', g2p.Query("voooo")));
            Assert.Equal("m iy", string.Join(' ', g2p.Query("meeee")));
            // Dictionary pronunciation; the model predicts "k ah l ah n ah l".
            Assert.Equal("k er n ah l", string.Join(' ', g2p.Query("colonel")));
            Assert.Equal("k er n ah l", string.Join(' ', g2p.Query("Colonel")));
            Assert.Equal("k er n ah l", string.Join(' ', g2p.Query("COLONEL")));
        }

        [Fact]
        public void GermanG2pTest() {
            var g2p = new GermanG2p();
            // Nouns are capitalised in text but lowercase in the dictionary;
            // the model predicts "rr eh s t q aw rr aa n t".
            Assert.Equal("rr eh sh t ooh rr aa", string.Join(' ', g2p.Query("Restaurant")));
        }

        [Fact]
        public void GermanMarzipanG2pTest() {
            var g2p = new GermanMarzipanG2p();
            // Out-of-dictionary words containing ö, ü, and ß rely on the ONNX model.
            Assert.Equal("t oeh n ex", string.Join(' ', g2p.Query("töne")));
            Assert.Equal("b r ueh d er", string.Join(' ', g2p.Query("brüder")));
            Assert.Equal("g r oeh s ex", string.Join(' ', g2p.Query("größe")));
        }

        [Fact]
        public void JapaneseMonophoneG2pTest() {
            var g2p = new JapaneseMonophoneG2p();
            Assert.True(g2p.CaseSensitive);
            Assert.Equal("SP", string.Join(' ', g2p.Query("R")));
        }

        [Fact]
        public void G2pDictionaryIgnoreCaseTest() {
            var sensitive = G2pDictionary.NewBuilder()
                .AddSymbol("a", true)
                .AddEntry("Aa", new[] { "a" })
                .Build();
            Assert.True(sensitive.CaseSensitive);
            Assert.NotNull(sensitive.Query("Aa"));
            Assert.Null(sensitive.Query("aa"));

            var insensitive = G2pDictionary.NewBuilder()
                .IgnoreCase()
                .AddSymbol("a", true)
                .AddEntry("Aa", new[] { "a" })
                .Build();
            Assert.False(insensitive.CaseSensitive);
            Assert.NotNull(insensitive.Query("aa"));
            Assert.NotNull(insensitive.Query("AA"));

            Assert.Throws<System.InvalidOperationException>(() => G2pDictionary.NewBuilder()
                .AddSymbol("a", true)
                .AddEntry("a", new[] { "a" })
                .IgnoreCase());
        }

        [Fact]
        public void RussianG2pTest() {
            var g2p = new RussianG2p();
            Assert.Null(g2p.Query(""));
            Assert.Null(g2p.Query(","));
            Assert.Null(g2p.Query("-"));
            Assert.Equal("nn i vv je zh d ay", string.Join(' ', g2p.Query("невежда")));
            Assert.Equal("nn i vv je zh d ay", string.Join(' ', g2p.Query("?нев,.еж да ")));
            Assert.Equal("nn i nn i nn i nn i", string.Join(' ', g2p.Query("нененене")));
            Assert.Equal("d ay d ay d a d aa", string.Join(' ', g2p.Query("дададада")));
            // Sentence-initial capital; the model predicts "ss i g ay d nn i".
            Assert.Equal("ss i v oo d nn i", string.Join(' ', g2p.Query("Сегодня")));
        }

        [Fact]
        public void PortugueseG2pTest() {
            var g2p = new PortugueseG2p();
            Assert.Null(g2p.Query(""));
            Assert.Null(g2p.Query(","));
            Assert.Null(g2p.Query("-"));
            Assert.Equal("i~ v e R n e s", string.Join(' ', g2p.Query("inverness")));
            Assert.Equal("i~ v e R n e s", string.Join(' ', g2p.Query("inve  rn,.ess")));
            Assert.Equal("p i r i m i tS i", string.Join(' ', g2p.Query("pírímítí")));
        }

        [Fact]
        public void ArpabetPlusG2pTest() {
            var g2p = new ArpabetPlusG2p();
            Assert.Null(g2p.Query(""));
            Assert.Null(g2p.Query(","));
            Assert.Null(g2p.Query("-"));
            Assert.Equal("f l aa p tr aa p ih k ax", string.Join(' ', g2p.Query("floptropica")));
            Assert.Equal("f l aa p tr aa p ih k ax", string.Join(' ', g2p.Query("%fl,optro pica")));
            Assert.Equal("s l ey d", string.Join(' ', g2p.Query("slayed")));
            Assert.Equal("d er eh k sh ax n", string.Join(' ', g2p.Query("direction")));
        }
    }
}
