FROM python:3.12-alpine
WORKDIR /app
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt
COPY server ./server
COPY web ./web
ENV PORT=8070 WOLKENWERK_DATEN=/data PYTHONUNBUFFERED=1
VOLUME /data
EXPOSE 8070
HEALTHCHECK --interval=30s --timeout=5s CMD wget -qO- http://127.0.0.1:${PORT}/api/gesund || exit 1
CMD ["python", "-u", "server/app.py"]
