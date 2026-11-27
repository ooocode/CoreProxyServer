using CoreProxy.ViewModels;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.IO;
using System.Text;

namespace CoreProxy.Exe.Tests
{
    /// <summary>AnthropicProxy 节点：缺省 = 不启用；写错 = 启动时立刻报错，不能静默退化成「转发明文」</summary>
    [TestClass]
    public sealed class AnthropicProxyOptionsTests
    {
        // ---------------- 启用/禁用 ----------------

        [TestMethod]
        public void 没有该节点时不启用()
        {
            Assert.IsNull(AnthropicProxyOptions.Load(BuildConfiguration("""{ "Servers": [] }""")));
        }

        [TestMethod]
        public void Enabled为false时不启用()
        {
            Assert.IsNull(AnthropicProxyOptions.Load(BuildConfiguration(
                """
                {
                  "AnthropicProxy": {
                    "Enabled": false,
                    "ListenPort": 8790,
                    "Target": "https://example.com/anthropic"
                  }
                }
                """)));
        }

        /// <summary>仓库里那份真实的 appsettings.json 必须能被解析：注释、结尾逗号都不能把它顶掉</summary>
        [TestMethod]
        public void 仓库里的配置可以正常解析()
        {
            var options = AnthropicProxyOptions.Load(ServerConfig.LoadConfiguration(AppContext.BaseDirectory));

            Assert.IsNotNull(options);
            Assert.IsTrue(options.ListenPort is > 0 and <= 65535);
            Assert.IsTrue(options.Target.Scheme is "http" or "https");
            Assert.IsTrue(options.MinBytes >= 0);
        }

        // ---------------- 正常解析 ----------------

        [TestMethod]
        public void 各字段按配置解析()
        {
            var options = AnthropicProxyOptions.Load(BuildConfiguration(
                """
                {
                  "AnthropicProxy": {
                    "ListenPort": 8791,
                    "Target": "https://example.com:5001/anthropic",
                    "Mode": "gzip",
                    "MinBytes": 4096,
                    "Verbose": false
                  }
                }
                """));

            Assert.IsNotNull(options);
            Assert.AreEqual(8791, options.ListenPort);
            Assert.AreEqual("https://example.com:5001/anthropic", options.Target.ToString());
            Assert.AreEqual(AnthropicCompressionMode.Gzip, options.Mode);
            Assert.AreEqual(4096, options.MinBytes);
            Assert.IsFalse(options.Verbose);
        }

        /// <summary>默认 br：实测比 gzip 小一个数量级</summary>
        [TestMethod]
        public void Mode缺省为br()
        {
            var options = AnthropicProxyOptions.Load(BuildConfiguration(
                """
                {
                  "AnthropicProxy": { "ListenPort": 8790, "Target": "https://example.com/anthropic" }
                }
                """));

            Assert.IsNotNull(options);
            Assert.AreEqual(AnthropicCompressionMode.Br, options.Mode);
            Assert.AreEqual(1024, options.MinBytes);
            Assert.IsTrue(options.Verbose);
        }

        // ---------------- 写错了要报错 ----------------

        [TestMethod]
        public void 未知配置项时报错()
        {
            var exception = Assert.ThrowsException<InvalidOperationException>(() =>
                AnthropicProxyOptions.Load(BuildConfiguration(
                    """
                    {
                      "AnthropicProxy": { "ListenPort": 8790, "Target": "https://e.com/a", "Mdoe": "br" }
                    }
                    """)));

            StringAssert.Contains(exception.Message, "Mdoe");
        }

        [TestMethod]
        public void 缺少Target时报错()
        {
            var exception = Assert.ThrowsException<InvalidOperationException>(() =>
                AnthropicProxyOptions.Load(BuildConfiguration(
                    """{ "AnthropicProxy": { "ListenPort": 8790 } }""")));

            StringAssert.Contains(exception.Message, "Target");
        }

        [TestMethod]
        public void 缺少ListenPort时报错()
        {
            var exception = Assert.ThrowsException<InvalidOperationException>(() =>
                AnthropicProxyOptions.Load(BuildConfiguration(
                    """{ "AnthropicProxy": { "Target": "https://e.com/a" } }""")));

            StringAssert.Contains(exception.Message, "ListenPort");
        }

        [TestMethod]
        public void 端口越界时报错()
        {
            Assert.ThrowsException<InvalidOperationException>(() =>
                AnthropicProxyOptions.Load(BuildConfiguration(
                    """{ "AnthropicProxy": { "ListenPort": 70000, "Target": "https://e.com/a" } }""")));
        }

        [TestMethod]
        public void Target不是绝对地址时报错()
        {
            Assert.ThrowsException<InvalidOperationException>(() =>
                AnthropicProxyOptions.Load(BuildConfiguration(
                    """{ "AnthropicProxy": { "ListenPort": 8790, "Target": "/anthropic" } }""")));
        }

        [TestMethod]
        public void Mode填了不认识的值时报错()
        {
            var exception = Assert.ThrowsException<InvalidOperationException>(() =>
                AnthropicProxyOptions.Load(BuildConfiguration(
                    """{ "AnthropicProxy": { "ListenPort": 8790, "Target": "https://e.com/a", "Mode": "zstd" } }""")));

            StringAssert.Contains(exception.Message, "zstd");
        }

        // ---------------- 辅助 ----------------

        private static IConfigurationRoot BuildConfiguration(string json)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return new ConfigurationBuilder().AddJsonStream(stream).Build();
        }
    }
}
