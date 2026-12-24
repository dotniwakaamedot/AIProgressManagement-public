using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Scheduler.Core.Tests.WindowsTasks;

internal static class ProbeExecution
{
    public static async Task RunAsync(Func<Task> verify, Func<Task> cleanup)
    {
        Exception? failure = null;
        try
        {
            await verify();
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            try
            {
                await cleanup();
            }
            catch (Exception cleanupFailure) when (failure is not null)
            {
                throw new AggregateException("試験本体と後片付けの両方が失敗しました。", failure, cleanupFailure);
            }
        }
    }
}

[TestClass]
public sealed class ProbeExecutionTests
{
    [TestMethod]
    public async Task CleanupRunsOnceAfterSuccessfulVerification()
    {
        var steps = new List<string>();
        await ProbeExecution.RunAsync(
            () => { steps.Add("verify"); return Task.CompletedTask; },
            () => { steps.Add("cleanup"); return Task.CompletedTask; });
        CollectionAssert.AreEqual(new[] { "verify", "cleanup" }, steps);
    }

    [TestMethod]
    public async Task BothFailuresAreRetainedInOrder()
    {
        var verification = new AssertFailedException("登録結果の不一致");
        var cleanup = new InvalidOperationException("解除失敗");
        var error = await Assert.ThrowsExceptionAsync<AggregateException>(() =>
            ProbeExecution.RunAsync(() => Task.FromException(verification), () => Task.FromException(cleanup)));

        Assert.AreEqual(2, error.InnerExceptions.Count);
        Assert.AreSame(verification, error.InnerExceptions[0]);
        Assert.AreSame(cleanup, error.InnerExceptions[1]);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SingleFailureIsRethrownUnwrapped(bool failVerification)
    {
        var failure = new InvalidOperationException();
        var error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            ProbeExecution.RunAsync(
                () => failVerification ? Task.FromException(failure) : Task.CompletedTask,
                () => failVerification ? Task.CompletedTask : Task.FromException(failure)));
        Assert.AreSame(failure, error);
    }
}
