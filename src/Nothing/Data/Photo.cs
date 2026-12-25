using System;

namespace Nothing;

internal sealed record Photo(Guid Id, string Name, int Width, int Height, ImageEncoding Encoding = ImageEncoding.Jpeg)
{
    public string Extension()
    {
        if (Encoding != ImageEncoding.Png)
        {
            return ".jpg";
        }
        return ".png";
    }

    public string MimeType()
    {
        if (Encoding != ImageEncoding.Png)
        {
            return "image/jpeg";
        }
        return "image/png";
    }
}
