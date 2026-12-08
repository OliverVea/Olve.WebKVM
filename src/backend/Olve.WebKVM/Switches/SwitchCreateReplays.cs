using Olve.WebKVM.Targets;

namespace Olve.WebKVM.Switches;

/// <summary>
/// What <c>POST /api/switches</c> answered per <c>Idempotency-Key</c>, for <see cref="CreateReplays{TResponse}.Retention"/>:
/// a retry with the key gets the first answer instead of adding again. Memory only; after a restart a retry answers 409,
/// its switch's key being taken.
/// </summary>
public sealed class SwitchCreateReplays(TimeProvider time) : CreateReplays<Contract.SwitchesCreateResponse>(time);
