using System;
using System.Collections.Generic;
using System.Linq;

namespace OneShader.Glsl;

/// <summary>
/// The packing algorithm of GLSL ES (1.00 Appendix A section 7, 3.00 section 11): a grid of rows of four components, filled in
/// a fixed order without splitting a variable. WebGL takes exactly the programs this accepts.
/// </summary>
internal static class GlslVaryingPacker
{
    /// <summary>More rows than any device has; keeps the work bounded whatever limit the host gives.</summary>
    public const int MaxRows = 1024;

    private const int MaxDepth = 64;

    /// <summary>A vector or scalar, or an array of vectors or matrices: one rectangle in the grid.</summary>
    internal sealed class Item
    {
        /// <summary>The variable it is part of, for the log.</summary>
        public required string Name { get; init; }

        /// <summary>Components of each vector in it.</summary>
        public required int Components { get; init; }

        /// <summary>Matrices or vectors in it.</summary>
        public required int Count { get; init; }

        /// <summary>Vectors of each element that hold values: the columns of a matrix, else 1.</summary>
        public int Vectors { get; init; } = 1;

        /// <summary>Rows each element reserves: a matCxR counts as the square of the larger of C and R.</summary>
        public int RowsEach { get; init; } = 1;

        /// <summary>Columns it reserves: a mat2 takes complete rows.</summary>
        public required int Width { get; init; }

        public bool Flat { get; init; }

        public bool Centroid { get; init; }

        public int Row { get; set; }

        public int Column { get; set; }

        public int Height => Count * RowsEach;

        /// <summary>mat4, mat2, vec4, mat3, vec3, vec2, float.</summary>
        public int Rank => Vectors > 1 || RowsEach > 1
            ? RowsEach == 4 ? 0 : RowsEach == 2 ? 1 : 3
            : Width switch { 4 => 2, 3 => 4, 2 => 5, _ => 6 };
    }

    /// <summary>
    /// Takes a variable apart into the rectangles it packs as: struct members count as variables of their own. False when
    /// there is more than <paramref name="capacity"/> components left.
    /// </summary>
    public static bool Flatten(GlslType type, string name, bool flat, bool centroid, List<Item> items, ref long capacity, int depth = 0)
    {
        long count = 1;
        var element = type;
        while (element.IsArray && depth++ < MaxDepth)
        {
            count *= element.Length;
            element = element.Element!;
            if (count > capacity)
            {
                return false;
            }
        }

        if (depth >= MaxDepth)
        {
            return false;
        }

        if (element.IsStruct)
        {
            for (long i = 0; i < count; i++)
            {
                foreach (var field in element.Struct!.Fields)
                {
                    if (!Flatten(field.Type, name, flat, centroid, items, ref capacity, depth + 1))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        int size = element.IsMatrix ? Math.Max(element.Columns, element.Rows) : 1;
        int components = element.IsMatrix || element.Kind == GlslTypeKind.Vector ? element.Rows : 1;
        int width = !element.IsMatrix ? components : size == 2 ? 4 : size;
        capacity -= count * size * width;
        if (capacity < 0)
        {
            return false;
        }

        items.Add(new Item
        {
            Name = name,
            Components = components,
            Count = (int)count,
            Vectors = element.IsMatrix ? element.Columns : 1,
            RowsEach = size,
            Width = width,
            Flat = flat,
            Centroid = centroid,
        });
        return true;
    }

    /// <summary>Gives every item its row and column. Returns the first item that does not fit, or null.</summary>
    public static Item? Pack(IReadOnlyList<Item> items, int rows)
    {
        var used = new bool[rows * 4];

        // What the values of each row are: 0 nothing yet, 1 smooth, 2 flat. A row never holds both.
        var kinds = new byte[rows];

        bool Free(int row, int column, Item item) =>
            !used[(row * 4) + column] && (kinds[row] == 0 || kinds[row] == (item.Flat ? 2 : 1));

        bool Fits(int row, int column, Item item)
        {
            for (int r = row; r < row + item.Height; r++)
            {
                for (int c = column; c < column + item.Width; c++)
                {
                    if (!Free(r, c, item))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        // The lowest row from which the column has room for the item, or -1.
        int Lowest(int column, Item item)
        {
            for (int row = 0; row + item.Height <= rows; row++)
            {
                if (Fits(row, column, item))
                {
                    return row;
                }
            }

            return -1;
        }

        foreach (var item in items.OrderBy(i => i.Rank).ThenBy(i => i.Flat ? 0 : 1).ThenByDescending(i => i.Count))
        {
            int row = -1;
            int column = 0;
            if (item.Width == 1)
            {
                // The column with the least room left that still takes it.
                int least = int.MaxValue;
                for (int c = 0; c < 4; c++)
                {
                    int room = 0;
                    for (int r = 0; r < rows; r++)
                    {
                        room += Free(r, c, item) ? 1 : 0;
                    }

                    if (room < least && Lowest(c, item) is >= 0 and var at)
                    {
                        (least, row, column) = (room, at, c);
                    }
                }
            }
            else
            {
                row = Lowest(0, item);
                if (row < 0 && item.Width == 2)
                {
                    // Out of rows: from the bottom, beside what is there.
                    for (int r = rows - item.Height; r >= 0 && row < 0; r--)
                    {
                        for (int c = 1; c <= 2 && row < 0; c++)
                        {
                            if (Fits(r, c, item))
                            {
                                (row, column) = (r, c);
                            }
                        }
                    }
                }
            }

            if (row < 0)
            {
                return item;
            }

            (item.Row, item.Column) = (row, column);
            for (int r = row; r < row + item.Height; r++)
            {
                kinds[r] = item.Flat ? (byte)2 : (byte)1;
                used.AsSpan((r * 4) + column, item.Width).Fill(true);
            }
        }

        return null;
    }
}
