////////////////////////////////////////////////////////////////////////////
//
// GitReader - Lightweight Git local repository traversal library.
// Copyright (c) Kouji Matsui (@kozy_kekyo, @kekyo@mi.kekyo.net)
//
// Licensed under Apache-v2: https://opensource.org/licenses/Apache-2.0
//
////////////////////////////////////////////////////////////////////////////

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GitOrbita.Repository;

/// <summary>
/// Represents a Git object ContentAddress value (SHA-1).
/// </summary>
[DebuggerDisplay("{PrettyPrint}")]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct ContentAddress : IEquatable<ContentAddress>
{
    /// <summary>
    /// The size of the ContentAddress in bytes (20 bytes for SHA-1).
    /// </summary>
    public static readonly int Size = 20;

    private long hashCode0;
    private long hashCode8;
    private int hashCode16;

    /// <summary>
    /// Initializes a new instance of the ContentAddress struct from a byte array.
    /// </summary>
    /// <param name="hashCode">The byte array containing the ContentAddress value. Must be at least 20 bytes long.</param>
    /// <exception cref="ArgumentException">Thrown when the ContentAddress array is less than 20 bytes.</exception>
    public ContentAddress(byte[] hashCode)
    {
        if (hashCode.Length < 20)
        {
            throw new ArgumentException("Invalid ContentAddress size.");
        }

        fixed (void* pl = &this.hashCode0)
        {
            Marshal.Copy(hashCode, 0, (nint)pl, 20);
        }
    }

    /// <summary>
    /// Initializes a new instance of the ContentAddress struct from a byte array at a specified offset.
    /// </summary>
    /// <param name="hashCode">The byte array containing the ContentAddress value.</param>
    /// <param name="offset">The offset in the array where the ContentAddress begins.</param>
    /// <exception cref="ArgumentException">Thrown when the remaining array length from offset is less than 20 bytes.</exception>
    public ContentAddress(byte[] hashCode, int offset)
    {
        if ((hashCode.Length - offset) < 20)
        {
            throw new ArgumentException("Invalid ContentAddress size.");
        }

        fixed (void* pl = &this.hashCode0)
        {
            Marshal.Copy(hashCode, offset, (nint)pl, 20);
        }
    }

    /// <summary>
    /// Initializes a new instance of the ContentAddress struct from a hexadecimal string representation.
    /// </summary>
    /// <param name="hashString">The hexadecimal string representation of the ContentAddress (40 characters).</param>
    /// <exception cref="ArgumentException">Thrown when the ContentAddress string is invalid.</exception>
    public ContentAddress(string hashString)
    {
        fixed (void* pl = &this.hashCode0)
        {
            if (!TryParse(hashString, (byte*)pl))
            {
                throw new ArgumentException("Invalid ContentAddress string.");
            }
        }
    }

    /// <summary>
    /// Gets the ContentAddress value as a byte array.
    /// </summary>
    public readonly byte[] HashCode
    {
        get
        {
            var hashCode = new byte[20];
            fixed (void* p = &this.hashCode0)
            {
                Marshal.Copy((nint)p, hashCode, 0, 20);
            }
            return hashCode;
        }
    }

    private string PrettyPrint =>
        this.ToString();

    /// <summary>
    /// Determines whether the specified ContentAddress is equal to the current ContentAddress.
    /// </summary>
    /// <param name="rhs">The ContentAddress to compare with the current ContentAddress.</param>
    /// <returns>true if the specified ContentAddress is equal to the current ContentAddress; otherwise, false.</returns>
    public readonly bool Equals(ContentAddress rhs) =>
        this.hashCode0 == rhs.hashCode0 &&
        this.hashCode8 == rhs.hashCode8 &&
        this.hashCode16 == rhs.hashCode16;

    readonly bool IEquatable<ContentAddress>.Equals(ContentAddress rhs) =>
        this.Equals(rhs);

    /// <summary>
    /// Determines whether the specified object is equal to the current ContentAddress.
    /// </summary>
    /// <param name="obj">The object to compare with the current ContentAddress.</param>
    /// <returns>true if the specified object is equal to the current ContentAddress; otherwise, false.</returns>
    public readonly override bool Equals(object? obj) =>
        obj is ContentAddress rhs && this.Equals(rhs);

    /// <summary>
    /// Returns the ContentAddress code for this instance.
    /// </summary>
    /// <returns>A 32-bit signed integer that is the ContentAddress code for this instance.</returns>
    public readonly override int GetHashCode()
    {
        fixed (void* p = &this.hashCode0)
        {
            int* pi = (int*)p;
            var sum = *pi++;    // sizeof(int) * 5 = 20
            sum ^= *pi++;
            sum ^= *pi++;
            sum ^= *pi++;
            sum ^= *pi++;
            return sum;
        }
    }

    /// <summary>
    /// Returns a string representation of the ContentAddress in lowercase hexadecimal format.
    /// </summary>
    /// <returns>A lowercase hexadecimal string representation of the ContentAddress.</returns>
    public readonly override string ToString() =>
        BitConverter.ToString(this.HashCode).
        Replace("-", string.Empty).
        ToLowerInvariant();

    /// <summary>
    /// Implicitly converts a byte array to a ContentAddress.
    /// </summary>
    /// <param name="hashCode">The byte array to convert.</param>
    /// <returns>A ContentAddress instance created from the byte array.</returns>
    public static implicit operator ContentAddress(byte[] hashCode) =>
        new(hashCode);
    
    /// <summary>
    /// Implicitly converts a hexadecimal string to a ContentAddress.
    /// </summary>
    /// <param name="hashString">The hexadecimal string to convert.</param>
    /// <returns>A ContentAddress instance created from the string.</returns>
    public static implicit operator ContentAddress(string hashString) =>
        new(hashString);

    private static bool TryParse(string hashString, byte* pl)
    {
        if (hashString.Length != (20 * 2))
        {
            return false;
        }

        static bool TryParseHexNumber(char ch, out byte value)
        {
            if (ch >= '0' && ch <= '9')
            {
                value = (byte)(ch - '0');
                return true;
            }
            else if(ch >= 'a' && ch <= 'f')
            {
                value = (byte)(ch - 'a' + 10);
                return true;
            }
            else if(ch >= 'A' && ch <= 'F')
            {
                value = (byte)(ch - 'A' + 10);
                return true;
            }
            else
            {
                value = default;
                return false;
            }
        }

        for (var index = 0; index < 40; index += 2)
        {
            var ch1 = hashString[index];
            if (!TryParseHexNumber(ch1, out var v1))
            {
                return false;
            }

            var ch0 = hashString[index + 1];
            if (!TryParseHexNumber(ch0, out var v0))
            {
                return false;
            }

            *pl = (byte)(v1 << 4 | v0);
            pl++;
        }

        return true;
    }

    /// <summary>
    /// Tries to parse a hexadecimal string representation to a ContentAddress.
    /// </summary>
    /// <param name="hashString">The hexadecimal string to parse.</param>
    /// <param name="ContentAddress">When this method returns, contains the parsed ContentAddress if the conversion succeeded, or a default ContentAddress if the conversion failed.</param>
    /// <returns>true if the conversion succeeded; otherwise, false.</returns>
    public static bool TryParse(string hashString, out ContentAddress ContentAddress)
    {
        ContentAddress = default;

        fixed (void* pl = &ContentAddress.hashCode0)
        {
            return TryParse(hashString, (byte*)pl);
        }
    }

    // D37 span parser used by the direct commit-header reader. It exists so the
    // header path can parse tree/parent object ids straight from the UTF-8
    // object bytes without first allocating a 40-character string. The hex
    // grammar is identical to the string overload above (R-1): SHA-1 is still
    // the only accepted width, and upper/lower case hex are both accepted.
    //
    // Why a separate byte overload? The direct loader has already decoded the
    // commit object into a pooled byte buffer. Routing through the string
    // overload would allocate one 40-char string per tree and parent edge and
    // then allocate the 20-byte struct through the public constructor, which is
    // exactly the per-commit garbage D37 is removing. This overload writes the
    // two hex nibbles directly into the fixed struct fields.
    //
    // The method is internal because callers outside the repository project do
    // not need to know the object-id storage layout. ReadCommitAsync and the
    // public string parser remain unchanged, so there is only one repository
    // contract for consumers (D4/R-1).
    internal static bool TryParse(ReadOnlySpan<byte> hashString, out ContentAddress ContentAddress)
    {
        // Default on every failure path. A caller must not be able to use a
        // half-parsed address when the method returns false.
        ContentAddress = default;

        // The weird address layout is a fixed 20-byte struct. Writing through
        // the pointer directly avoids a temporary byte[] per parent edge, which
        // matters because the browse window has one or more parent ids per row.
        fixed (void* pl = &ContentAddress.hashCode0)
        {
            return TryParse(hashString, (byte*)pl);
        }
    }

    // Byte-level twin of the private string parser. Keeping the same loop shape
    // and the same uppercase/lowercase acceptance makes the direct path's
    // validation identical; the only difference is that the source characters
    // are bytes and the destination is written through the pointer.
    private static bool TryParse(ReadOnlySpan<byte> hashString, byte* pl)
    {
        // SHA-1 is the only supported width (R-1); a SHA-256 repository must be
        // rejected at this boundary rather than silently sliced to 20 bytes.
        if (hashString.Length != (20 * 2))
        {
            return false;
        }

        // Same nibble table as the string parser. A local function keeps the
        // hot loop free of helper-call overhead after inlining.
        static bool TryParseHexNumber(byte ch, out byte value)
        {
            // Decimal digits are the most common case in real object ids.
            if (ch >= (byte)'0' && ch <= (byte)'9')
            {
                value = (byte)(ch - (byte)'0');
                return true;
            }
            // Lowercase hex is what Git writes; accept it without allocating a
            // string or calling a Unicode hex helper.
            else if (ch >= (byte)'a' && ch <= (byte)'f')
            {
                value = (byte)(ch - (byte)'a' + 10);
                return true;
            }
            // Uppercase is accepted by the public string parser as well; keep
            // that parity so repository tests and real refs can use either.
            else if (ch >= (byte)'A' && ch <= (byte)'F')
            {
                value = (byte)(ch - (byte)'A' + 10);
                return true;
            }
            else
            {
                value = default;
                return false;
            }
        }

        // Two characters become one object-id byte. A malformed character
        // returns false without partially writing a usable address; the caller
        // treats that as an invalid commit/parent OID (R-9).
        for (var index = 0; index < 40; index += 2)
        {
            var ch1 = hashString[index];
            if (!TryParseHexNumber(ch1, out var v1))
            {
                return false;
            }

            var ch0 = hashString[index + 1];
            if (!TryParseHexNumber(ch0, out var v0))
            {
                return false;
            }

            // High nibble then low nibble; the pointer advances to the next
            // byte so the final memory layout is the same 20-byte address used
            // by the rest of the repository.
            *pl = (byte)(v1 << 4 | v0);
            pl++;
        }

        return true;
    }

    /// <summary>
    /// Parses a hexadecimal string representation to a ContentAddress.
    /// </summary>
    /// <param name="hashString">The hexadecimal string to parse.</param>
    /// <returns>A ContentAddress instance parsed from the string.</returns>
    /// <exception cref="ArgumentException">Thrown when the ContentAddress string is invalid.</exception>
    public static ContentAddress Parse(string hashString) =>
        TryParse(hashString, out var address) ?
            address : throw new ArgumentException("Invalid ContentAddress string.");
}
