using OnnxRuntime.CPU;
using PluginCore.Onnx;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class OnnxRuntimeSessionTests
{
    [TestMethod]
    public void InferInt64_MultipleOutputs_UsesDeclaredOrderUnlessNamed()
    {
        // Opset 13: Cast(ids) then Neg(cast); graph outputs are [negative, cast], opposite to node order.
        var model = Convert.FromBase64String(
            "CAg6ggEKHAoDaWRzEgRjYXN0IgRDYXN0KgkKAnRvGAGgAQIKFQoEY2FzdBIIbmVnYXRpdmUiA05lZxIMbXVsdGktb3V0cHV0WhEKA2lkcxIKCggIBxIECgIIAmIWCghuZWdhdGl2ZRIKCggIARIECgIIAmISCgRjYXN0EgoKCAgBEgQKAggCQgIQDQ==");
        using IInferenceSession session = new MInferenceSession();
        session.InitSession(model);
        Assert.AreEqual("ids", session.InputNames.Single());
        Assert.HasCount(2, session.OutputShape);
        List<(string, Memory<int>, Memory<long>)> inputs = [("ids", new int[] { 2 }, new long[] { 7, -3 })];
        using var cancellation = new CancellationTokenSource();
        var first = session.InferInt64(inputs);
        var named = session.InferInt64(inputs, "cast");
        var cancellable = session.InferInt64(inputs, "cast", cancellation.Token);
        cancellation.Cancel();
        var error = Assert.ThrowsExactly<OperationCanceledException>(() =>
            session.InferInt64(inputs, "cast", cancellation.Token));
        Assert.AreEqual(cancellation.Token, error.CancellationToken);

        session.Dispose();
        Assert.HasCount(0, session.InputNames);
        Assert.HasCount(0, session.OutputShape);
        Assert.ThrowsExactly<InvalidOperationException>(() => session.InferInt64(inputs));
        CollectionAssert.AreEqual(new[] { -7f, 3f }, first.ToArray());
        CollectionAssert.AreEqual(new[] { 7f, -3f }, named.ToArray());
        CollectionAssert.AreEqual(named.ToArray(), cancellable.ToArray());
    }
}
