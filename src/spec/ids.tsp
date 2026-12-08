import "@olivervea/typespec-csharp";

namespace Service;

/** An opaque id: a uuid string. */
@format("uuid")
scalar Uuid extends string;
