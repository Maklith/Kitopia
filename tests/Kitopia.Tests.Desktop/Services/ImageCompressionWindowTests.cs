using Kitopia.Desktop.Features.Services.Plugin;
using KitopiaEx.ImageCompression;
using PluginCore;
using PluginCore.Media;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class ImageCompressionWindowTests
{
    [TestMethod]
    public void PluginDependency_FfmpegAutoGen_UsesHostAssemblyIdentity()
    {
        var path = typeof(ImageCompressionWindow).Assembly.Location;
        var context = new AssemblyLoadContextH(path, "image-compression-sdk-test", new Dictionary<string, string>());
        try
        {
            Assert.AreSame(typeof(FFmpeg.AutoGen.ffmpeg).Assembly,
                context.LoadFromAssemblyName(typeof(FFmpeg.AutoGen.ffmpeg).Assembly.GetName()));
            Assert.AreEqual("PluginCore", typeof(Ffmpeg).Assembly.GetName().Name);
            var action = new KitopiaEx.Actions.ImageCompressionAction();
            Assert.AreEqual("kitopiaex/image-compression", action.Definition.Id);
            Assert.IsTrue(action.Definition.Surfaces.HasFlag(ActionSurface.Home));
        }
        finally { context.Unload(); }
    }
}
