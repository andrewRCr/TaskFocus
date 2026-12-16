using System.ComponentModel.DataAnnotations;

namespace TaskFocusAPI.Models;

public sealed record EmailChangeProof([Required, StringLength(8192)] string Proof);
