using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core.USTx {
    public class CrossSynthesisExpressionTest {
        [Fact]
        public void DoesNotRegisterLegacyCrossSynthesisExpressions() {
            var project = new UProject();

            Ustx.AddDefaultExpressions(project);

            Assert.DoesNotContain("clry", project.expressions.Keys);
            Assert.DoesNotContain("xsy", project.expressions.Keys);
        }
    }
}
