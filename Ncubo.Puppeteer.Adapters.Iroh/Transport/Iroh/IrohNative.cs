using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using N0.IrohNet;

namespace Choreography.Transport.Iroh
{
    // The binding is a verbatim csbindgen projection of the iroh C FFI: opaque
    // structs behind raw pointers, Rust-owned strings and buffers, status codes
    // instead of exceptions. These helpers are the only place that spells out
    // the ownership rules, so the wrappers above them read as ordinary code.
    //
    // Ownership rules that matter (from the FFI source, not from the header):
    //   - A `char*` returned by an `*_as_str` / `*_as_base32` call is Rust-owned
    //     and must go back through `rust_free_string` exactly once.
    //   - Functions that take a Box BY VALUE (`endpoint_close`, `connection_close`,
    //     `send_stream_finish`, `endpoint_addr_free`, ...) CONSUME it: the pointer
    //     is dangling afterwards and must never be freed again.
    //   - Every blocking call holds a tokio read guard on the object for its whole
    //     duration; consuming that object from another thread meanwhile is a
    //     use-after-free. The wrappers therefore only ever release an object on
    //     the thread that finished blocking on it, or after proving nobody is.
    internal static unsafe class IrohNative
    {
        internal static string TakeRustString(byte* rustString)
        {
            if (rustString == null)
                throw new IOException("The iroh binding returned a null string");
            string value = Marshal.PtrToStringUTF8((IntPtr)rustString) ?? string.Empty;
            iroh.rust_free_string(rustString);
            return value;
        }

        // The FFI reads C strings, so the terminator has to travel with the bytes.
        internal static byte[] NullTerminated(string value)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));
            return Encoding.UTF8.GetBytes(value + "\0");
        }

        internal static slice_ref_uint8 Slice(byte* pointer, int length)
        {
            return new slice_ref_uint8 { ptr = pointer, len = (nuint)length };
        }

        internal static slice_mut_uint8 MutableSlice(byte* pointer, int length)
        {
            return new slice_mut_uint8 { ptr = pointer, len = (nuint)length };
        }

        internal static bool IsOk(EndpointResult result)
        {
            return result == EndpointResult.ENDPOINT_RESULT_OK;
        }

        internal static void ThrowIfFailed(EndpointResult result, string operation)
        {
            if (operation == null) throw new ArgumentNullException(nameof(operation));
            if (!IsOk(result))
                throw new IOException($"iroh {operation} failed: {result}");
        }
    }
}
