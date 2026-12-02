(function () {
  const frame = document.querySelector("iframe");
  const width = Number(frame.width);
  const height = Number(frame.height);

  function fit() {
    const scale = Math.min(innerWidth / width, innerHeight / height);
    frame.style.left = (innerWidth - width * scale) / 2 + "px";
    frame.style.top = (innerHeight - height * scale) / 2 + "px";
    frame.style.transform = "scale(" + scale + ")";
  }

  window.addEventListener("resize", fit);
  fit();
}());