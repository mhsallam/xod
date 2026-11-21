using System;
using System.IO;
using Xod;
using Xunit;

namespace Xod.Tests
{
    /// <summary>
    /// ISS-156: the CLI takes a password from an environment variable (<c>--password-env NAME</c>) or the first line of the
    /// standard input (<c>--password-stdin</c>), as well as an argument (<c>--password</c>), which any process on the
    /// machine can read. Every command reads it the one way. The tool targets .NET 9 only, so this test does too
    /// (Xod.Tests.csproj).
    /// </summary>
    public class XodCliPasswordTests : IDisposable
    {
        private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "xod-clipwd-" + Guid.NewGuid().ToString("N")[..8]);
        private readonly string variable = "XOD_TEST_PASSWORD_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(variable, null);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        public class CpRow
        {
            public int Id { get; set; }
            public string Name { get; set; }
        }

        private string Database(string name, string password)
        {
            string dir = Path.Combine(tempRoot, name);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "data.xod");
            using var db = new XodContext(path, password);
            db.Insert(new CpRow { Name = "one" });
            return path;
        }

        private static (int Code, string Out, string Err) Run(string input, params string[] args)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            int code = Xod.Cli.Program.Run(args, output, error, input == null ? null : new StringReader(input));
            return (code, output.ToString(), error.ToString());
        }

        [Fact]
        public void A_query_reads_the_password_from_an_environment_variable()
        {
            string path = Database("env", "correct horse");
            Environment.SetEnvironmentVariable(variable, "correct horse");
            var run = Run(null, "query", path, "SELECT Name FROM CpRow", "--format", "csv", "--password-env", variable);
            Assert.True(run.Code == 0, run.Err);
            Assert.Contains("one", run.Out);
        }

        [Fact]
        public void A_query_reads_the_password_from_the_standard_input()
        {
            string path = Database("stdin", "correct horse");
            var run = Run("correct horse" + Environment.NewLine, "query", path, "SELECT Name FROM CpRow", "--format", "csv", "--password-stdin");
            Assert.True(run.Code == 0, run.Err);
            Assert.Contains("one", run.Out);
        }

        [Fact]
        public void Secure_and_loose_take_the_password_from_an_environment_variable()
        {
            string path = Database("secure", null);
            Environment.SetEnvironmentVariable(variable, "correct horse");
            Assert.Equal(0, Run(null, "secure", path, "--password-env", variable).Code);
            using (var db = new XodContext(path, "correct horse"))
                Assert.Equal("one", db.Find<CpRow>(r => r.Id == 1).Name);
            Assert.Equal(0, Run(null, "loose", path, "--password-env", variable).Code);
            using (var db = new XodContext(path))
                Assert.Equal("one", db.Find<CpRow>(r => r.Id == 1).Name);
        }

        [Fact]
        public void A_password_given_two_ways_is_refused()
        {
            string path = Database("two", "correct horse");
            Environment.SetEnvironmentVariable(variable, "correct horse");
            var run = Run("correct horse", "stats", path, "--password", "correct horse", "--password-env", variable);
            Assert.Equal(1, run.Code);
            Assert.Contains("one way", run.Err);
            Assert.Equal(1, Run("correct horse", "stats", path, "--password-env", variable, "--password-stdin").Code);
        }

        [Fact]
        public void An_unset_variable_or_an_empty_input_is_refused_and_nothing_is_changed()
        {
            string path = Database("missing", null);
            var run = Run(null, "secure", path, "--password-env", variable);
            Assert.Equal(1, run.Code);
            Assert.Contains(variable, run.Err);
            Assert.Equal(1, Run("", "secure", path, "--password-stdin").Code);
            using var db = new XodContext(path);
            Assert.Equal("one", db.Find<CpRow>(r => r.Id == 1).Name);
        }

        // Input piped in is UTF-8, a byte order mark dropped: read in the console's code page, a password with a character
        // outside ASCII was another password, and secure set that one (review of ISS-156).
        [Fact]
        public void A_password_piped_in_is_read_as_utf8()
        {
            string path = Database("utf8", null);
            byte[] piped = new System.Text.UTF8Encoding(true).GetPreamble();
            piped = [.. piped, .. System.Text.Encoding.UTF8.GetBytes("p\u00e4ssw\u00f6rd\r\n")];
            var error = new StringWriter();
            int code = Xod.Cli.Program.Run(new[] { "secure", path, "--password-stdin" }, new StringWriter(), error, Xod.Cli.Program.Utf8Input(new MemoryStream(piped)));
            Assert.True(code == 0, error.ToString());
            using var db = new XodContext(path, "p\u00e4ssw\u00f6rd");
            Assert.Equal("one", db.Find<CpRow>(r => r.Id == 1).Name);
        }

        // A password flag with nothing after it is refused, not taken for no password (review of ISS-156).
        [Fact]
        public void A_password_flag_without_its_value_is_refused()
        {
            string path = Database("bare", null);
            var run = Run(null, "stats", path, "--password-env");
            Assert.Equal(1, run.Code);
            Assert.Contains("--password-env needs a value", run.Err);
            Assert.Equal(1, Run(null, "stats", path, "--password").Code);
        }

        // A usage line names the three ways, so it doesn't read as a password given as an argument.
        [Fact]
        public void A_usage_line_names_the_ways_to_give_a_password()
        {
            var run = Run(null, "secure");
            Assert.Equal(1, run.Code);
            Assert.Contains("--password-env <NAME> | --password-stdin | --password <pwd>", run.Err);
        }

        [Fact]
        public void The_help_names_the_three_ways()
        {
            var run = Run(null, "--help");
            Assert.Contains("--password-env <NAME>", run.Out);
            Assert.Contains("--password-stdin", run.Out);
            Assert.Contains("other processes on the machine can read", run.Out);
        }
    }
}
