package su.rapier.proxy;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.ImageDecoder;
import android.net.Uri;
import android.util.AtomicFile;
import android.util.Base64;

import java.io.File;
import java.io.IOException;

final class Wallpaper {
    private static final int MAX_SIDE = 2200;

    static String update(Context context, Uri source, boolean reset) throws IOException {
        var file = new AtomicFile(new File(context.getFilesDir(), "background.jpg"));
        if (reset) file.delete();
        if (source != null) {
            var input = ImageDecoder.createSource(context.getContentResolver(), source);
            Bitmap photo = ImageDecoder.decodeBitmap(input, (decoder, info, src) -> {
                decoder.setAllocator(ImageDecoder.ALLOCATOR_SOFTWARE);
                var size = info.getSize();
                int w = size.getWidth(), h = size.getHeight();
                double scale = Math.min(1, (double) MAX_SIDE / Math.max(w, h));
                decoder.setTargetSize(Math.max(1, (int) (w * scale)), Math.max(1, (int) (h * scale)));
            });
            try {
                var out = file.startWrite();
                try {
                    if (!photo.compress(Bitmap.CompressFormat.JPEG, 89, out)) throw new IOException();
                    file.finishWrite(out);
                } catch (IOException | RuntimeException error) {
                    file.failWrite(out);
                    throw error;
                }
            } finally { photo.recycle(); }
        }
        if (!file.getBaseFile().exists()) return "";
        return Base64.encodeToString(file.readFully(), Base64.NO_WRAP);
    }
}
