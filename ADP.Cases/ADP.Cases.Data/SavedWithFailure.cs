using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ShiftSoftware.ShiftEntity.EFCore;
using ShiftSoftware.ShiftEntity.Model;

namespace ShiftSoftware.ADP.Cases.Data;

/// <summary>
/// The answer for a request whose save was committed although a step after the commit failed, the way the framework's
/// own CRUD endpoints answer it: as a success, with the saved record, the failure as the message and the
/// <see cref="ShiftEntityResponse.SavedWithFailure"/> marker. Answering it as an error would make the user retry a
/// change that is already saved.
/// </summary>
public static class SavedWithFailure
{
    public static ShiftEntityResponse<T> Answer<T>(AfterCommitException saved, T? entity, IServiceProvider services)
    {
        Log(saved, services);

        return new ShiftEntityResponse<T>
        {
            Entity = entity,
            Message = saved.SavedMessage(),
            Additional = new() { [ShiftEntityResponse.SavedWithFailure] = true },
        };
    }

    /// <summary>For an answer that cannot carry a message, such as a file: the failure is only logged.</summary>
    public static void Log(AfterCommitException saved, IServiceProvider services)
    {
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(SavedWithFailure).FullName!);

        foreach (var failure in saved.Failures)
            logger?.LogError(failure, "A save was committed, but a step that runs after the commit failed. The request is answered as saved.");
    }
}
