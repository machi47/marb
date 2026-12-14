namespace Marb.Modules.Files;

/// <summary>Fail closed on unknown receipts and provider writes. This is a
/// decision about whether cancellation may start, not proof that bytes or
/// reservations have already been removed. Caller still verifies provider state.</summary>
public static class UploadRecoveryPolicy
{
    public static bool CanCancel(string phase,Guid? original,Guid? temporary,bool? originalAttempted,
        bool? temporaryAttempted,bool? stageAttempted,string? stageId,string? stageTag)
    {
        if(phase is not ("starting" or "receiving" or "staged" or "cancelling"))return false;
        if(original==Guid.Empty||temporary==Guid.Empty)return false;
        if(original is null&&originalAttempted!=false)return false;
        if(temporary is null&&temporaryAttempted!=false)return false;
        if(stageId is not null||stageTag is not null)
            return !string.IsNullOrEmpty(stageId)&&!string.IsNullOrEmpty(stageTag);
        // Unknown legacy journals and timed-out provider writes are not proof
        // that the stage is absent. Never release quota or issue blind deletes.
        return stageAttempted==false;
    }
}
