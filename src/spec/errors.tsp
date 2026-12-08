import "@typespec/http";

using Http;

namespace Service;

/** One problem of a failed request. A failure answers an array of them. */
model Problem {
  message: string;
  tags: string[];
  severity: int32;
  isRetryable: boolean;
  source: string | null;
  exceptionSummary: string | null;
}

@error
model BadRequest {
  @statusCode status: 400;
  @body problems: Problem[];
}

@error
model NotFound {
  @statusCode status: 404;
  @body problems: Problem[];
}

/** The request clashes with another resource: a switch key another switch has. */
@error
model Conflict {
  @statusCode status: 409;
  @body problems: Problem[];
}

/** A device the request needs can't take it now; the problems' tags say why. */
@error
model ServiceUnavailable {
  @statusCode status: 503;

  /** Seconds to wait before retrying; sent only when the wait is known. */
  @header("Retry-After") retryAfter?: int32;

  @body problems: Problem[];
}
