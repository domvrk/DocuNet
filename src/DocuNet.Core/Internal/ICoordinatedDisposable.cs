using DocuNet.Core.Documents;

namespace DocuNet.Core.Internal;

/// <summary>
/// A backing resource of a <see cref="Document"/> that coordinates its own disposal with the pages being rendered.
/// </summary>
/// <remarks>
/// <see cref="Document.Dispose"/> passes every call on to such a resource, and holds no lock meanwhile: only the
/// resource can tell a call it must hold up until the running renders end from one made by such a render itself, which
/// it must not. <see cref="IDisposable.Dispose"/> must therefore be safe to call repeatedly and from several threads,
/// and each call that returns must leave the resource released, or at least never reading the caller's input again
/// once the read that made the call has ended.
/// </remarks>
internal interface ICoordinatedDisposable : IDisposable;
