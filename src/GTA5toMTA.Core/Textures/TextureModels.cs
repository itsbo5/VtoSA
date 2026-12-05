using System.Collections.Generic;

namespace GTA5toMTA.Core.Textures
{
    public enum TxdCompressionFormat
    {
        Dxt1,
        Dxt3,
        Dxt5,
        /// <summary>Uncompressed D3DFMT_A8R8G8B8; mip data is BGRA.</summary>
        Rgba8888
    }

    /// <summary>What to do with a texture's alpha channel, decided from the materials that use it.</summary>
    public enum TextureAlphaMode
    {
        /// <summary>Keep alpha (some material using the texture is translucent or alpha-tested).</summary>
        Keep,
        /// <summary>Drop alpha: only opaque materials use it, so alpha would make SA blend them.</summary>
        Strip,
        /// <summary>GTA V paint shaders: low alpha means "show the paint colour". Composite RGB over white, drop alpha.</summary>
        CompositeOverWhite
    }

    public sealed class ConvertedTexture
    {
        public string OriginalName { get; set; }
        public string Name { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public TxdCompressionFormat Format { get; set; }
        public bool HasAlpha { get; set; }
        /// <summary>The decoded source had alpha (before <see cref="AlphaMode"/> was applied).</summary>
        public bool SourceHadAlpha { get; set; }
        public TextureAlphaMode AlphaMode { get; set; }
        public List<byte[]> MipLevels { get; set; } = new List<byte[]>();
    }
}
